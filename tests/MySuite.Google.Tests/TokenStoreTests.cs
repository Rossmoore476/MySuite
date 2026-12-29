using System.Text;
using MySuite.Core;

namespace MySuite.Google.Tests;

public sealed class TokenStoreTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("mysuite-").FullName;

    [Fact]
    public void Token_file_is_encrypted_for_this_Windows_user()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is part of Windows.");
        if (!OperatingSystem.IsWindows()) return; // Tells the analyzer what the line above tells xunit.

        var store = new TokenStore(_folder, new DpapiProtector());
        store.Save(new("123"), "1//secret-token");

        var file = File.ReadAllBytes(Path.Combine(_folder, "123.bin"));
        Assert.DoesNotContain("secret-token", Encoding.Latin1.GetString(file));
        Assert.Equal("1//secret-token", new TokenStore(_folder, new DpapiProtector()).Load(new("123")));

        file[^1] ^= 1;
        File.WriteAllBytes(Path.Combine(_folder, "123.bin"), file);
        Assert.Null(store.Load(new("123")));
    }

    [Fact]
    public void Deleted_token_is_gone()
    {
        var store = new TokenStore(_folder, new XorProtector());
        store.Save(new("123"), "a");
        store.Delete(new("123"));
        store.Delete(new("123"));
        Assert.Null(store.Load(new("123")));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../../evil")]
    public void Ids_that_could_escape_the_folder_are_refused(string id) =>
        Assert.Throws<ArgumentException>(() => new TokenStore(_folder, new XorProtector()).Save(new AccountId(id), "a"));

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
