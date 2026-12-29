using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace MySuite.Google;

/// <summary>Proof key for code exchange (RFC 7636, S256): a stolen code is useless without the verifier.</summary>
public sealed record Pkce(string Verifier)
{
    public string Challenge => Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));

    public static Pkce Create() => new(RandomText());

    /// <summary>256 random bits as 43 URL-safe characters; also used for the state value.</summary>
    internal static string RandomText() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public override string ToString() => "Pkce";
}
