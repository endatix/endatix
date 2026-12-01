using Endatix.Core.Abstractions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Identity.Authentication;

/// <summary>Counts wrong passwords per account and sets the temporary lock.</summary>
internal interface IFailedSignIns
{
    /// <summary>
    /// Runs on every refused sign-in, so each refusal costs the same round trip. Counts one wrong password for
    /// <paramref name="userId"/>, or changes nothing when it is <see cref="FailedSignIns.NO_ACCOUNT"/>.
    /// </summary>
    Task RecordAsync(long userId, CancellationToken cancellationToken);

    /// <summary>Resets the count after a successful sign-in. Writes only when the count is above zero.</summary>
    Task ClearAsync(long userId, CancellationToken cancellationToken);
}

/// <summary>
/// Each write is one statement, so parallel sign-ins never conflict and every wrong password counts.
/// The statements leave <c>ConcurrencyStamp</c> alone and touch no access input: on a user row only the tenant is one.
/// </summary>
internal sealed class FailedSignIns(
    AppIdentityDbContext identityDbContext,
    IOptions<IdentityOptions> identityOptions,
    IDateTimeProvider dateTimeProvider) : IFailedSignIns
{
    /// <summary>The id <see cref="RecordAsync"/> takes when no account may be counted: it matches no row.</summary>
    public const long NO_ACCOUNT = 0;

    /// <inheritdoc/>
    public Task RecordAsync(long userId, CancellationToken cancellationToken)
    {
        var lockout = identityOptions.Value.Lockout;
        var maxAttempts = lockout.MaxFailedAccessAttempts;
        var now = dateTimeProvider.UtcNow;
        var lockedUntil = now + lockout.DefaultLockoutTimeSpan;

        // Every SET reads the row as it was, so the count and the lock change together. A row already locked is
        // left as it is, and a longer lock (an administrator's) is never shortened.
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

    /// <inheritdoc/>
    public Task ClearAsync(long userId, CancellationToken cancellationToken) =>
        identityDbContext.Users.IgnoreQueryFilters()
            .Where(user => user.Id == userId && user.AccessFailedCount > 0)
            .ExecuteUpdateAsync(setters => setters.SetProperty(user => user.AccessFailedCount, 0), cancellationToken);
}
