using System.Text.Json;

namespace MySuite.Google;

/// <summary>The user's own Google OAuth client, from the JSON file Google Cloud lets them download.</summary>
/// <remarks>For desktop apps Google doesn't treat the client secret as secret, but the token calls still need it.</remarks>
public sealed record GoogleClient(string ClientId, string ClientSecret)
{
    public override string ToString() => "GoogleClient";

    public static GoogleClient Load(string path) => Parse(File.ReadAllText(path));

    // The file also lists sign-in addresses. They're ignored on purpose: a tampered file
    // must not be able to send tokens anywhere but Google.
    public static GoogleClient Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("web", out _))
                throw new FormatException("This is a client for a website. In Google Cloud, create an OAuth client of type Desktop app.");
            var client = root.GetProperty("installed");
            var id = client.GetProperty("client_id").GetString();
            var secret = client.GetProperty("client_secret").GetString();
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(secret)) return new(id, secret);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
        }
        throw new FormatException("This isn't a Google desktop client file. Download the JSON of a Desktop app client from Google Cloud.");
    }
}

/// <summary>Where sign-in happens. Only tests and the fake Google change these.</summary>
public sealed record GoogleEndpoints(Uri Authorization, Uri Token, Uri Revoke)
{
    public static GoogleEndpoints Google { get; } = new(
        new("https://accounts.google.com/o/oauth2/v2/auth"),
        new("https://oauth2.googleapis.com/token"),
        new("https://oauth2.googleapis.com/revoke"));
}
