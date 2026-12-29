using System.Diagnostics;
using MySuite.Core;
using MySuite.Google;

// Tries the real Google sign-in from a console. It asks only for the account's identity, no mail or calendar access.
if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("SignInCheck needs Windows, which encrypts the saved sign-in.");
    return 1;
}
if (args is not ([_, "add" or "check"] or [_, "remove", _]))
{
    Console.WriteLine("""
        SignInCheck <client.json> add              sign in with an account in your browser
        SignInCheck <client.json> check            check every saved sign-in still works
        SignInCheck <client.json> remove <email>   withdraw access and forget the account
        """);
    return 1;
}

var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MySuite.SignInCheck");
var saved = new SettingsFile<SavedAccounts>(Path.Combine(folder, "accounts.json"));
var store = new TokenStore(Path.Combine(folder, "accounts"), new DpapiProtector());
using var http = new HttpClient();

try
{
    var oauth = new GoogleOAuth(http, GoogleClient.Load(args[0]));
    var accounts = saved.Load().Accounts;
    switch (args[1])
    {
        case "add":
            Console.WriteLine("Finish signing in in your browser. Press Ctrl+C to give up.");
            var result = await oauth.SignInAsync("SignInCheck", [],
                url => Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true }));
            store.Save(result.Account.Id, result.RefreshToken);
            saved.Save(new() { Accounts = [.. accounts.Where(a => a.Id != result.Account.Id.Value), new(result.Account.Id.Value, result.Account.Email)] });
            Console.WriteLine($"Signed in: {result.Account.Email}");
            return 0;

        case "check":
            if (accounts.Count == 0) Console.WriteLine("No accounts yet. Use add first.");
            var allWork = true;
            foreach (var account in accounts)
            {
                try
                {
                    await new AccessTokens(new(account.Id), store, oauth).GetAsync();
                    Console.WriteLine($"{account.Email}: signed in");
                }
                catch (SignInRequiredException)
                {
                    allWork = false;
                    Console.WriteLine($"{account.Email}: sign in again");
                }
            }
            return allWork ? 0 : 2;

        default:
            var match = accounts.FirstOrDefault(a => a.Email.Equals(args[2], StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                Console.Error.WriteLine("That account isn't saved here.");
                return 1;
            }
            if (store.Load(new(match.Id)) is { } refreshToken) await oauth.RevokeAsync(refreshToken);
            store.Delete(new(match.Id));
            saved.Save(new() { Accounts = [.. accounts.Where(a => a != match)] });
            Console.WriteLine($"Removed: {match.Email}");
            return 0;
    }
}
catch (Exception e) when (e is GoogleSignInException or HttpRequestException or FormatException or IOException)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

internal sealed record SavedAccount(string Id, string Email);

internal sealed record SavedAccounts
{
    public List<SavedAccount> Accounts { get; init; } = [];
}
