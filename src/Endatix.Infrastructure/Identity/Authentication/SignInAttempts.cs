using Endatix.Core.Abstractions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Identity.Authentication;

/// <summary>Counts wrong passwords per account and decides when sign-in is locked.</summary>
internal interface ISignInAttempts
{
    /// <summary>Whether any lock is in force for <paramref name="user"/>: the temporary one or an administrator's.</summary>
    bool IsLockedOut(AppUser user);

    /// <summary>
    /// Runs on every refused sign-in, so each refusal costs the same round trip whatever the reason. Counts one
    /// wrong password when <paramref name="user"/> is an account that is not locked; otherwise changes nothing.
    /// </summary>
    Task RecordRefusedAsync(AppUser? user, bool passwordVerified, CancellationToken cancellationToken);

    /// <summary>Resets the count after a successful sign-in. Writes only when the count is above zero.</summary>
    Task ResetAsync(long userId, CancellationToken cancellationToken);
}

/// <summary>
/// Each write is one statement, so parallel sign-ins never conflict and every wrong password counts.
/// The statements leave <c>ConcurrencyStamp</c> alone and touch no access input: on a user row only the tenant is one.
/// </summary>
internal sealed class SignInAttempts(
    AppIdentityDbContext identityDbContext,
    IOptions<IdentityOptions> identityOptions,
    IDateTimeProvider dateTimeProvider,
    ILogger<SignInAttempts> logger) : ISignInAttempts
{
    /// <summary>The id the attempt statement takes when no account may be counted: it matches no row.</summary>
    private const long NO_ACCOUNT = 0;

    /// <inheritdoc/>
    public bool IsLockedOut(AppUser user) => AccountLock.IsLockedOut(user.LockoutEnd, dateTimeProvider.UtcNow);

    /// <inheritdoc/>
    public async Task RecordRefusedAsync(AppUser? user, bool passwordVerified, CancellationToken cancellationToken)
    {
        var counted = user is not null && !passwordVerified && !IsLockedOut(user);
        await CountFailedAsync(counted ? user!.Id : NO_ACCOUNT, cancellationToken);
        if (user is not null)
        {
            logger.LogInformation("Sign-in refused for user {UserId}", user.Id);
        }
    }

    /// <inheritdoc/>
    public Task ResetAsync(long userId, CancellationToken cancellationToken) =>
        identityDbContext.Users.IgnoreQueryFilters()
            .Where(user => user.Id == userId && user.AccessFailedCount > 0)
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.AccessFailedCount, 0), cancellationToken);

    private Task CountFailedAsync(long userId, CancellationToken cancellationToken)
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
