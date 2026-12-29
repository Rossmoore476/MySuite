using MySuite.Core;

namespace MySuite.Google;

/// <summary>Hands out one account's access token, kept in memory only and refreshed before it expires.</summary>
public sealed class AccessTokens(AccountId account, TokenStore store, GoogleOAuth oauth, TimeProvider? time = null)
{
    private static readonly TimeSpan RefreshEarly = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _refreshing = new(1);
    private AccessToken? _current;

    public AccountId Account { get; } = account;

    /// <param name="rejected">A token Google just answered 401 to; it won't be handed out again.</param>
    /// <exception cref="SignInRequiredException">The user has to sign in again.</exception>
    public async Task<string> GetAsync(string? rejected = null, CancellationToken ct = default)
    {
        await _refreshing.WaitAsync(ct);
        try
        {
            if (_current is { } token && token.Value != rejected && token.Expires - RefreshEarly > _time.GetUtcNow())
                return token.Value;

            var refreshToken = store.Load(Account) ?? throw new SignInRequiredException(Account);
            _current = await oauth.RefreshAsync(refreshToken, ct);
            return _current.Value;
        }
        catch (GoogleSignInException e) when (e.Code == "invalid_grant")
        {
            _current = null;
            throw new SignInRequiredException(Account, e);
        }
        finally
        {
            _refreshing.Release();
        }
    }
}
