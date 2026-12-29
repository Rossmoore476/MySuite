using System.Net;
using System.Web;
using MySuite.Core;

namespace MySuite.Google.Tests;

public sealed class SignInTests : IDisposable
{
    private const string Scope = "https://www.googleapis.com/auth/tasks";

    private readonly FakeSignIn _google = new();

    [Fact]
    public void Pkce_matches_the_example_in_RFC_7636() => Assert.Equal(
        "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", new Pkce("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk").Challenge);

    [Fact]
    public void Pkce_verifiers_are_long_enough_and_never_repeat()
    {
        var verifiers = Enumerable.Range(0, 100).Select(_ => Pkce.Create().Verifier).ToHashSet();
        Assert.Equal(100, verifiers.Count);
        Assert.All(verifiers, v => Assert.Matches("^[A-Za-z0-9_-]{43}$", v));
    }

    [Fact]
    public async Task Sign_in_returns_the_account_and_proves_the_code_is_ours()
    {
        AnswerSignIn(_google.IdToken());
        Uri? opened = null;
        var page = Task.FromResult("");

        var result = await SignInAsync(url =>
        {
            opened = url;
            page = Browser(url, q => $"code=the%2Fcode&state={q["state"]}");
        });

        Assert.Equal(new Account(new("1001"), "a@example.com", "Zoë"), result.Account);
        Assert.Equal("refresh-new", result.RefreshToken);
        Assert.Contains("return to MyTasks", await page);

        var asked = HttpUtility.ParseQueryString(opened!.Query);
        Assert.Equal($"{Scope} openid email profile", asked["scope"]);
        Assert.Equal("S256", asked["code_challenge_method"]);
        Assert.Equal("offline", asked["access_type"]);
        Assert.StartsWith("http://127.0.0.1:", asked["redirect_uri"]);

        var sent = HttpUtility.ParseQueryString(_google.Server.LogEntries.Single().RequestMessage!.Body!);
        Assert.Equal("the/code", sent["code"]);
        Assert.Equal(asked["redirect_uri"], sent["redirect_uri"]);
        Assert.Equal(asked["code_challenge"], new Pkce(sent["code_verifier"]!).Challenge);
    }

    [Theory]
    [InlineData("code=x&state=wrong", "state_mismatch")]
    [InlineData("code=x", "state_mismatch")]
    public async Task Answer_with_the_wrong_state_is_refused_before_the_code_is_used(string query, string expected)
    {
        AnswerSignIn(_google.IdToken());
        var error = await Assert.ThrowsAsync<GoogleSignInException>(() => SignInAsync(url => _ = Browser(url, _ => query)));
        Assert.Equal(expected, error.Code);
        Assert.Equal(0, _google.Calls("/token"));
    }

    [Fact]
    public async Task Pressing_cancel_in_the_browser_is_reported()
    {
        var error = await Assert.ThrowsAsync<GoogleSignInException>(() =>
            SignInAsync(url => _ = Browser(url, q => $"error=access_denied&state={q["state"]}")));
        Assert.Equal("access_denied", error.Code);
    }

    [Fact]
    public async Task Unticked_permission_is_reported()
    {
        AnswerSignIn(_google.IdToken(), scope: "openid");
        var error = await Assert.ThrowsAsync<GoogleSignInException>(() => SignInAsync(Approve));
        Assert.Equal("missing_scopes", error.Code);
    }

    [Theory]
    [InlineData("someone-else", "https://accounts.google.com", 3600)]
    [InlineData("test-client", "https://evil.example", 3600)]
    [InlineData("test-client", "https://accounts.google.com", -1)]
    public async Task Id_token_for_someone_else_is_refused(string audience, string issuer, int validSeconds)
    {
        AnswerSignIn(_google.IdToken(audience, issuer, validSeconds));
        var error = await Assert.ThrowsAsync<GoogleSignInException>(() => SignInAsync(Approve));
        Assert.Equal("bad_id_token", error.Code);
    }

    [Fact]
    public async Task Waiting_for_the_browser_can_be_cancelled()
    {
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _google.OAuth.SignInAsync("MyTasks", [Scope], _ => cancel.Cancel(), ct: cancel.Token));
    }

    [Fact]
    public async Task Access_token_is_reused_until_five_minutes_before_it_expires()
    {
        _google.AnswerNumberedTokens();
        var tokens = Tokens();
        Assert.Equal("access-1", await tokens.GetAsync(ct: Ct));
        _google.Time.Advance(TimeSpan.FromMinutes(54));
        Assert.Equal("access-1", await tokens.GetAsync(ct: Ct));
        _google.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("access-2", await tokens.GetAsync(ct: Ct));
    }

    [Fact]
    public async Task Requests_at_the_same_time_share_one_refresh()
    {
        _google.AnswerNumberedTokens();
        var tokens = Tokens();
        var all = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => tokens.GetAsync(ct: Ct)));
        Assert.All(all, t => Assert.Equal("access-1", t));
        Assert.Equal(1, _google.Calls("/token"));
    }

    [Fact]
    public async Task Withdrawn_access_asks_to_sign_in_again()
    {
        _google.AnswerToken(400, new { error = "invalid_grant" });
        var error = await Assert.ThrowsAsync<SignInRequiredException>(() => Tokens().GetAsync(ct: Ct));
        Assert.Equal(FakeSignIn.Account, error.Account);
    }

    [Fact]
    public async Task Server_trouble_does_not_ask_to_sign_in_again()
    {
        _google.AnswerToken(503, new { error = "backend" });
        await Assert.ThrowsAsync<HttpRequestException>(() => Tokens().GetAsync(ct: Ct));
    }

    [Theory]
    [InlineData("{\"web\":{\"client_id\":\"a\",\"client_secret\":\"b\"}}", "Desktop app")]
    [InlineData("{\"installed\":{\"client_id\":\"a\"}}", "desktop client file")]
    [InlineData("[]", "desktop client file")]
    [InlineData("not json", "desktop client file")]
    public void Wrong_client_files_are_explained(string json, string expected) =>
        Assert.Contains(expected, Assert.Throws<FormatException>(() => GoogleClient.Parse(json)).Message);

    [Fact]
    public void Desktop_client_file_is_read() => Assert.Equal(
        new GoogleClient("a", "b"), GoogleClient.Parse("{\"installed\":{\"client_id\":\"a\",\"client_secret\":\"b\",\"token_uri\":\"https://evil.example\"}}"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AccessTokens Tokens() => new(FakeSignIn.Account, _google.Store, _google.OAuth, _google.Time);

    private Task<SignInResult> SignInAsync(Action<Uri> openBrowser) =>
        _google.OAuth.SignInAsync("MyTasks", [Scope], openBrowser, ct: Ct);

    private void AnswerSignIn(string idToken, string scope = $"openid {Scope}") => _google.AnswerToken(200, new
    {
        access_token = "access", expires_in = 3600, refresh_token = "refresh-new", id_token = idToken, scope,
    });

    private void Approve(Uri url) => _ = Browser(url, q => $"code=x&state={q["state"]}");

    // Does what the browser does after the user decides, including its habit of asking for an icon first.
    private async Task<string> Browser(Uri url, Func<System.Collections.Specialized.NameValueCollection, string> answer)
    {
        var query = HttpUtility.ParseQueryString(url.Query);
        using var icon = await _google.Http.GetAsync(query["redirect_uri"] + "favicon.ico", Ct);
        Assert.Equal(HttpStatusCode.NotFound, icon.StatusCode);
        return await _google.Http.GetStringAsync($"{query["redirect_uri"]}?{answer(query)}", Ct);
    }

    public void Dispose() => _google.Dispose();
}
