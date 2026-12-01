using Endatix.Core.Abstractions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Identity.Authentication;

/// <summary>The session a successful sign-in opens: its refresh token, stored as a hash.</summary>
internal sealed record SignInSession(long UserId, string RefreshTokenHash, DateTime RefreshTokenExpireAt);

/// <summary>Counts wrong passwords per account, decides when sign-in is locked, and stores the session a sign-in opens.</summary>
internal interface ISignInAttempts
{
    /// <summary>Whether any lock is in force for <paramref name="user"/>: the temporary one or an administrator's.</summary>
    bool IsLockedOut(AppUser user);

    /// <summary>
    /// Runs on every refused sign-in, so each refusal costs the same round trip whatever the reason. Counts one
    /// wrong password when <paramref name="user"/> signs in with a password and is not locked; otherwise changes
    /// nothing. An account that signs in through an external provider has no password here, so it is never counted.
    /// </summary>
    Task RecordRefusedAsync(AppUser? user, bool passwordVerified, CancellationToken cancellationToken);

    /// <summary>Resets the count after a successful sign-in. Writes only when the count is above zero.</summary>
    Task ResetAsync(long userId, CancellationToken cancellationToken);

    /// <summary>Stores <paramref name="session"/> and the sign-in time. False when no account has its user id.</summary>
    Task<bool> StoreSessionAsync(SignInSession session, CancellationToken cancellationToken);
}

/// <summary>
/// Each write is one statement, so parallel sign-ins never conflict and every wrong password counts.
/// The statements leave <c>ConcurrencyStamp</c> alone and touch no access input: on a user row only the tenant is one.
/// </summary>
internal sealed class SignInAttempts(
    AppIdentityDbContext identityDbContext,
    IOptions<IdentityOptions> identityOptions,
    IDateTimeProvider dateTimeProvider) : ISignInAttempts
{
    /// <summary>The id the attempt statement takes when no account may be counted: it matches no row.</summary>
    private const long NO_ACCOUNT = 0;

    /// <inheritdoc/>
    public bool IsLockedOut(AppUser user) => AccountLock.IsLockedOut(user.LockoutEnd, dateTimeProvider.UtcNow);

    /// <inheritdoc/>
    public Task RecordRefusedAsync(AppUser? user, bool passwordVerified, CancellationToken cancellationToken)
    {
        // Not cancelled with the request: a client that hangs up after the password check still has the attempt counted.
        var counted = user is { IsExternal: false } && !passwordVerified && !IsLockedOut(user);
        return CountFailedAsync(counted ? user!.Id : NO_ACCOUNT, CancellationToken.None);
    }

    /// <inheritdoc/>
    public Task ResetAsync(long userId, CancellationToken cancellationToken) =>
        identityDbContext.Users.IgnoreQueryFilters()
            .Where(user => user.Id == userId && user.AccessFailedCount > 0)
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.AccessFailedCount, 0), cancellationToken);

    /// <inheritdoc/>
    public async Task<bool> StoreSessionAsync(SignInSession session, CancellationToken cancellationToken)
    {
        var signedInAt = dateTimeProvider.UtcNow;
        var rows = await identityDbContext.Users.IgnoreQueryFilters()
            .Where(user => user.Id == session.UserId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(user => user.LastLoginAt, signedInAt)
                .SetProperty(user => user.RefreshTokenHash, session.RefreshTokenHash)
                .SetProperty(user => user.RefreshTokenExpireAt, session.RefreshTokenExpireAt),
                cancellationToken);
        return rows == 1;
    }

    private Task<int> CountFailedAsync(long userId, CancellationToken cancellationToken)
    {
        var lockout = identityOptions.Value.Lockout;
        var maxAttempts = lockout.MaxFailedAccessAttempts;
        var now = dateTimeProvider.UtcNow;
        var lockedUntil = now + lockout.DefaultLockoutTimeSpan;

        // Every SET reads the row as it was, so the count and the lock change together. A row that is locked is left
        // as it is, so a lock is never shortened, an administrator's included.
        return identityDbContext.Users.IgnoreQueryFilters()
            .Where(user => user.Id == userId && (user.LockoutEnd == null || user.LockoutEnd <= now))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(user => user.LockoutEnabled, true)
                .SetProperty(user => user.AccessFailedCount, user =>
                    user.AccessFailedCount + 1 >= maxAttempts ? 0 : user.AccessFailedCount + 1)
                .SetProperty(user => user.LockoutEnd, user =>
                    user.AccessFailedCount + 1 >= maxAttempts ? lockedUntil : user.LockoutEnd),
                cancellationToken);
    }
}
