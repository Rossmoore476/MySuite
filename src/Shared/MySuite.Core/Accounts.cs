namespace MySuite.Core;

/// <summary>Google's stable account ID (the ID token's "sub"). Emails can change; this doesn't.</summary>
public readonly record struct AccountId(string Value)
{
    public override string ToString() => Value;
}

public enum AccountStatus
{
    Active,

    /// <summary>Google refused the saved sign-in; sync is paused until the user signs in again.</summary>
    SignInAgain,
}

public sealed record Account(
    AccountId Id,
    string Email,
    string Name,
    string? PictureUrl = null,
    AccountStatus Status = AccountStatus.Active)
{
    // Records print every property; keep emails and names out of logs.
    public override string ToString() => $"Account {Id}";
}
