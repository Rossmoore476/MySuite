using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using MySuite.Core;

namespace MySuite.Google;

public interface ITokenProtector
{
    byte[] Protect(byte[] plain);

    byte[] Unprotect(byte[] cipher);
}

/// <summary>Encrypts with a key only the signed-in Windows user has.</summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiProtector : ITokenProtector
{
    public byte[] Protect(byte[] plain) => ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);

    public byte[] Unprotect(byte[] cipher) => ProtectedData.Unprotect(cipher, null, DataProtectionScope.CurrentUser);
}

/// <summary>Keeps one encrypted refresh token per account, as &lt;folder&gt;/&lt;account ID&gt;.bin.</summary>
public sealed class TokenStore(string folder, ITokenProtector protector)
{
    public void Save(AccountId account, string refreshToken) =>
        AtomicFile.WriteAllBytes(PathOf(account), protector.Protect(Encoding.UTF8.GetBytes(refreshToken)));

    /// <summary>The token, or null if there's none or it can't be decrypted (a file copied from another PC, say).</summary>
    public string? Load(AccountId account)
    {
        var path = PathOf(account);
        if (!File.Exists(path)) return null;
        try
        {
            return Encoding.UTF8.GetString(protector.Unprotect(File.ReadAllBytes(path)));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public void Delete(AccountId account)
    {
        var path = PathOf(account);
        if (File.Exists(path)) File.Delete(path);
    }

    private string PathOf(AccountId account)
    {
        if (account.Value is not { Length: > 0 } id || !id.All(char.IsAsciiLetterOrDigit))
            throw new ArgumentException("Not a Google account ID.", nameof(account));
        return Path.Combine(folder, id + ".bin");
    }
}
