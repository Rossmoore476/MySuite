namespace MySuite.Core;

/// <summary>Nothing was sent because Windows reports no network.</summary>
public sealed class OfflineException() : HttpRequestException("There is no network connection.");

/// <summary>Google no longer accepts this account's saved sign-in.</summary>
public sealed class SignInRequiredException(AccountId account, Exception? inner = null)
    : Exception($"Account {account} needs to sign in again.", inner)
{
    public AccountId Account { get; } = account;
}
