using Endatix.Core.Abstractions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Identity.Authentication;

/// <summary>
/// The session a successful sign-in opens: its refresh token, stored as a hash. It is stored only while the account
/// still holds <see cref="SecurityStamp"/>, the stamp the session was checked against, so a sign-out, lock or password
/// change after the check stores nothing. A renewal sets <see cref="ReplacesRefreshTokenHash"/> to the hash it
/// checked, so it is stored only over that one.
/// </summary>
internal sealed record SignInSession(
    long UserId,
    string RefreshTokenHash,
    DateTime RefreshTokenExpireAt,
    string? SecurityStamp,
    string? ReplacesRefreshTokenHash = null);

/// <summary>
/// Counts wrong passwords per account, decides when sign-in is locked, and stores the session a sign-in opens or renews.
/// </summary>
internal interface ISignInAttempts
{
    /// <summary>Whether any lock is in force for <paramref name="user"/>: the temporary one or an administrator's.</summary>
    bool IsLockedOut(AppUser user);

    /// <summary>
    /// Runs on every refused sign-in, so each refusal costs the same round trip whatever the reason. Counts one
    /// wrong password when <paramref name="user"/> signs in with a password and is not locked; otherwise changes
    /// nothing. An account that signs in through an external provider has no password here, so it is never counted.
    /// </summary>
    Task RecordRefusedAsync(AppUser? user, bool passwordVerified);

    /// <summary>Resets the count after a successful sign-in. Writes only when the count is above zero.</summary>
    Task ResetAsync(long userId, CancellationToken cancellationToken);

    /// <summary>The account's current stamp, or null when no account has <paramref name="userId"/>.</summary>
    Task<string?> ReadSecurityStampAsync(long userId, CancellationToken cancellationToken);

    /// <summary>
    /// Stores <paramref name="session"/> and the sign-in time. False when no account has its user id, when its stamp
    /// is no longer the session's, or when an administrator has locked it.
    /// </summary>
    Task<bool> StoreSessionAsync(SignInSession session, CancellationToken cancellationToken);

    /// <summary>
    /// Stores <paramref name="session"/>'s new refresh token on renewal. False when <see cref="StoreSessionAsync"/>
    /// would be, or when the stored refresh token is no longer the one the session replaces.
    /// </summary>
    Task<bool> RenewSessionAsync(SignInSession session, CancellationToken cancellationToken);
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
    public Task RecordRefusedAsync(AppUser? user, bool passwordVerified)
    {
        // Not cancelled with the request: a client that disconnects after the password check still counts as an attempt.
        var counted = user is { IsExternal: false } && !passwordVerified && !IsLockedOut(user);
        return CountFailedAsync(counted ? user!.Id : NO_ACCOUNT, CancellationToken.None);
    }

    /// <inheritdoc/>
    public Task ResetAsync(long userId, CancellationToken cancellationToken) =>
        identityDbContext.Users
            .IgnoreQueryFilters()
            .Where(user => user.Id == userId && user.AccessFailedCount > 0)
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.AccessFailedCount, 0), cancellationToken);

    /// <inheritdoc/>
    public Task<string?> ReadSecurityStampAsync(long userId, CancellationToken cancellationToken) =>
        identityDbContext.Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => user.SecurityStamp)
            .SingleOrDefaultAsync(cancellationToken);

    /// <inheritdoc/>
    public Task<bool> StoreSessionAsync(SignInSession session, CancellationToken cancellationToken) =>
        WriteSessionAsync(session, dateTimeProvider.UtcNow, cancellationToken);

    /// <inheritdoc/>
    public Task<bool> RenewSessionAsync(SignInSession session, CancellationToken cancellationToken) =>
        WriteSessionAsync(session, signedInAt: null, cancellationToken);

    /// <summary>
    /// Writes only the session's columns. A full-row save of a row loaded earlier would write back an older count and
    /// lock, and the count statement leaves <c>ConcurrencyStamp</c> alone, so nothing would stop it.
    /// </summary>
    private async Task<bool> WriteSessionAsync(SignInSession session, DateTimeOffset? signedInAt, CancellationToken cancellationToken)
    {
        var rows = await identityDbContext.Users.IgnoreQueryFilters()
            .Where(user => user.Id == session.UserId && user.SecurityStamp == session.SecurityStamp)
            .Where(user => session.ReplacesRefreshTokenHash == null || user.RefreshTokenHash == session.ReplacesRefreshTokenHash)
            .Where(AccountLock.NotDeactivated)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(user => user.LastLoginAt, user => signedInAt ?? user.LastLoginAt)
                .SetProperty(user => user.RefreshTokenHash, session.RefreshTokenHash)
                .SetProperty(user => user.RefreshTokenExpireAt, session.RefreshTokenExpireAt),
                cancellationToken);

        if (rows != 1)
        {
            return false;
        }

        KeepLoadedRowInStep(session, signedInAt);
        return true;
    }

    /// <summary>
    /// A row this request already loaded takes the stored session as both its current and original values, and they
    /// are not marked modified, so a later save of the row neither writes the old session back nor writes this one
    /// again. A renewal leaves the loaded sign-in time as it is. A row the context does not track is left alone.
    /// </summary>
    internal void KeepLoadedRowInStep(SignInSession session, DateTimeOffset? signedInAt)
    {
        var loaded = identityDbContext.Users.Local.FindEntry(session.UserId);
        if (loaded is null)
        {
            return;
        }

        Store(loaded.Property(user => user.RefreshTokenHash), session.RefreshTokenHash);
        Store(loaded.Property(user => user.RefreshTokenExpireAt), session.RefreshTokenExpireAt);
        if (signedInAt is not null)
        {
            Store(loaded.Property(user => user.LastLoginAt), signedInAt);
        }
    }

    private static void Store<TValue>(PropertyEntry<AppUser, TValue> property, TValue value)
    {
        property.CurrentValue = value;
        property.OriginalValue = value;
        property.IsModified = false;
    }

    private Task<int> CountFailedAsync(long userId, CancellationToken cancellationToken)
    {
        var lockout = identityOptions.Value.Lockout;
        var maxAttempts = lockout.MaxFailedAccessAttempts;
        var now = dateTimeProvider.UtcNow;
        var lockedUntil = now + lockout.DefaultLockoutTimeSpan;

        // Every SET reads the row as it was, so the count and the lock change together. A row that is locked is left
        // as it is, so a lock is never shortened, an administrator's included.
        return identityDbContext.Users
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
