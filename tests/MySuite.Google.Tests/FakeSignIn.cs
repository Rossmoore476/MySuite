using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using MySuite.Core;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace MySuite.Google.Tests;

/// <summary>A local stand-in for Google's sign-in and API servers, with one signed-in account.</summary>
internal sealed class FakeSignIn : IDisposable
{
    public static readonly AccountId Account = new("1001");
    public static readonly GoogleClient Client = new("test-client", "test-secret");

    private readonly string _folder = Directory.CreateTempSubdirectory("mysuite-").FullName;

    public FakeSignIn()
    {
        Store = new(_folder, new XorProtector());
        Store.Save(Account, "refresh-1");
        OAuth = new(Http, Client, Endpoints, Time);
    }

    public WireMockServer Server { get; } = WireMockServer.Start();
    public JumpingTime Time { get; } = new();
    public HttpClient Http { get; } = new();
    public TokenStore Store { get; }
    public GoogleOAuth OAuth { get; }
    public GoogleEndpoints Endpoints => new(new(Server.Url + "/auth"), new(Server.Url + "/token"), new(Server.Url + "/revoke"));

    public void AnswerToken(int status, object body) => Server
        .Given(Request.Create().WithPath("/token").UsingPost())
        .RespondWith(Response.Create().WithStatusCode(status).WithBodyAsJson(body));

    /// <summary>Every refresh returns a new token: access-1, access-2 and so on.</summary>
    public void AnswerNumberedTokens()
    {
        var count = 0;
        Server.Given(Request.Create().WithPath("/token").UsingPost()).RespondWith(Response.Create().WithCallback(_ => new WireMock.ResponseMessage
        {
            StatusCode = 200,
            BodyData = new WireMock.Util.BodyData
            {
                DetectedBodyType = WireMock.Types.BodyType.String,
                BodyAsString = JsonSerializer.Serialize(new { access_token = $"access-{Interlocked.Increment(ref count)}", expires_in = 3600 }),
            },
        }));
    }

    public int Calls(string path) => Server.LogEntries.Count(e => e.RequestMessage!.Path == path);

    public string IdToken(string audience = "test-client", string issuer = "https://accounts.google.com", int validSeconds = 3600)
    {
        var claims = JsonSerializer.Serialize(new
        {
            iss = issuer, aud = audience, sub = "1001", email = "a@example.com", name = "Zoë",
            exp = (Time.GetUtcNow() + TimeSpan.FromSeconds(validSeconds)).ToUnixTimeSeconds(),
        });
        return $"e30.{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims))}.sig";
    }

    public void Dispose()
    {
        Server.Dispose();
        Http.Dispose();
        Directory.Delete(_folder, recursive: true);
    }
}

/// <summary>Not encryption: only for tests that must also run on Linux.</summary>
internal sealed class XorProtector : ITokenProtector
{
    public byte[] Protect(byte[] plain) => [.. plain.Select(b => (byte)(b ^ 0x5A))];
    public byte[] Unprotect(byte[] cipher) => Protect(cipher);
}
