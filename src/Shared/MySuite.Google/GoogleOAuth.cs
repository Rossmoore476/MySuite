using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MySuite.Core;

namespace MySuite.Google;

/// <param name="code">Google's error code, such as access_denied or invalid_grant.</param>
public sealed class GoogleSignInException(string code, string message) : Exception($"{message} ({code})")
{
    public string Code { get; } = code;
}

public sealed record AccessToken(string Value, DateTimeOffset Expires)
{
    public override string ToString() => "AccessToken";
}

public sealed record SignInResult(Account Account, string RefreshToken, AccessToken AccessToken)
{
    public override string ToString() => $"SignInResult {Account.Id}";
}

/// <summary>Google's desktop sign-in: system browser, loopback redirect, PKCE and a state check.</summary>
public sealed class GoogleOAuth(HttpClient http, GoogleClient client, GoogleEndpoints? endpoints = null, TimeProvider? time = null)
{
    private static readonly string[] IdentityScopes = ["openid", "email", "profile"];

    private readonly GoogleEndpoints _endpoints = endpoints ?? GoogleEndpoints.Google;
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <param name="scopes">The app's API scopes; the ones for the account's identity are always added.</param>
    /// <param name="loginHint">The email to preselect when signing an account in again.</param>
    public async Task<SignInResult> SignInAsync(
        string appName, IReadOnlyList<string> scopes, Action<Uri> openBrowser, string? loginHint = null, CancellationToken ct = default)
    {
        var pkce = Pkce.Create();
        var state = Pkce.RandomText();
        using var listener = new LoopbackListener();
        openBrowser(AuthorizationUrl(listener.RedirectUri, pkce, state, scopes, loginHint));
        var code = await listener.WaitForCodeAsync(state, appName, ct);

        var answer = await PostAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = pkce.Verifier,
            ["redirect_uri"] = listener.RedirectUri.AbsoluteUri,
        }, ct);
        if (answer.RefreshToken is null || answer.IdToken is null)
            throw new GoogleSignInException("incomplete_answer", "Google didn't return everything the sign-in needs.");

        // Google's consent page lets people untick individual permissions.
        var granted = answer.Scope?.Split(' ') ?? [];
        if (scopes.Except(granted).Any())
            throw new GoogleSignInException("missing_scopes", "Some permissions were left unticked. Sign in again and allow all of them.");

        return new(ReadIdToken(answer.IdToken), answer.RefreshToken, ToAccessToken(answer));
    }

    public async Task<AccessToken> RefreshAsync(string refreshToken, CancellationToken ct = default) =>
        ToAccessToken(await PostAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken }, ct));

    /// <summary>Withdraws this app's access. An already withdrawn token counts as success.</summary>
    public async Task RevokeAsync(string refreshToken, CancellationToken ct = default)
    {
        using var content = new FormUrlEncodedContent([new("token", refreshToken)]);
        using var response = await http.PostAsync(_endpoints.Revoke, content, ct);
        if (!response.IsSuccessStatusCode && ReadError(await response.Content.ReadAsStringAsync(ct)) != "invalid_token")
            response.EnsureSuccessStatusCode();
    }

    internal Uri AuthorizationUrl(Uri redirect, Pkce pkce, string state, IReadOnlyList<string> scopes, string? loginHint)
    {
        var query = new Dictionary<string, string>
        {
            ["client_id"] = client.ClientId,
            ["redirect_uri"] = redirect.AbsoluteUri,
            ["response_type"] = "code",
            ["scope"] = string.Join(' ', scopes.Concat(IdentityScopes).Distinct()),
            ["code_challenge"] = pkce.Challenge,
            ["code_challenge_method"] = "S256",
            ["state"] = state,
            ["access_type"] = "offline",
            ["prompt"] = "consent select_account",
        };
        if (loginHint is not null) query["login_hint"] = loginHint;
        return new UriBuilder(_endpoints.Authorization)
        {
            Query = string.Join('&', query.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}")),
        }.Uri;
    }

    private async Task<TokenAnswer> PostAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        form["client_id"] = client.ClientId;
        form["client_secret"] = client.ClientSecret;
        using var content = new FormUrlEncodedContent(form);
        using var response = await http.PostAsync(_endpoints.Token, content, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (response.IsSuccessStatusCode)
        {
            return JsonSerializer.Deserialize<TokenAnswer>(body) is { AccessToken: not null } answer
                ? answer
                : throw new GoogleSignInException("incomplete_answer", "Google's answer had no access token.");
        }
        if ((int)response.StatusCode < 500 && ReadError(body) is { } error)
            throw new GoogleSignInException(error, "Google refused the sign-in.");
        response.EnsureSuccessStatusCode();
        throw new InvalidOperationException();
    }

    private AccessToken ToAccessToken(TokenAnswer answer) =>
        new(answer.AccessToken!, _time.GetUtcNow() + TimeSpan.FromSeconds(answer.ExpiresIn));

    // The signature isn't checked because the token came straight from Google over TLS, which
    // OpenID Connect allows (Core 1.0, 3.1.3.7). The other claims still are.
    private Account ReadIdToken(string idToken)
    {
        try
        {
            using var document = JsonDocument.Parse(Base64Url.DecodeFromChars(idToken.Split('.')[1]));
            var claims = document.RootElement;
            if (claims.GetProperty("aud").GetString() == client.ClientId
                && claims.GetProperty("iss").GetString() is "https://accounts.google.com" or "accounts.google.com"
                && DateTimeOffset.FromUnixTimeSeconds(claims.GetProperty("exp").GetInt64()) > _time.GetUtcNow())
            {
                var email = claims.GetProperty("email").GetString()!;
                return new(new(claims.GetProperty("sub").GetString()!), email, Text("name") ?? email, Text("picture"));
            }

            string? Text(string claim) => claims.TryGetProperty(claim, out var value) ? value.GetString() : null;
        }
        catch (Exception e) when (e is JsonException or FormatException or IndexOutOfRangeException or KeyNotFoundException or InvalidOperationException)
        {
        }
        throw new GoogleSignInException("bad_id_token", "Google's answer didn't identify the account.");
    }

    private static string? ReadError(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                ? error.GetString() : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private sealed record TokenAnswer(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("id_token")] string? IdToken,
        [property: JsonPropertyName("scope")] string? Scope);
}
