using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Identity.Authentication;

/// <summary>
/// Reads the user row by id across tenants: renewal runs with no tenant, and an assumed session runs in another
/// tenant than the user's own.
/// </summary>
internal sealed class AccountGate(AppIdentityDbContext identityDbContext, ILogger<AccountGate> logger) : IAccountGate
{
    /// <inheritdoc />
    public Task<Result<string>> CanContinueAsync(long userId, string? sessionStamp, CancellationToken cancellationToken) =>
        DecideAsync(
            userId,
            account => sessionStamp is null ? "no session stamp" : RenewRefusal(account, sessionStamp),
            cancellationToken);

    /// <inheritdoc />
    public Task<Result<string>> CanRenewAsync(long userId, string? sessionStamp, CancellationToken cancellationToken) =>
        DecideAsync(userId, account => RenewRefusal(account, sessionStamp), cancellationToken);

    /// <inheritdoc />
    public Task<Result<string>> StartAsync(long userId, CancellationToken cancellationToken) =>
        DecideAsync(userId, StartRefusal, cancellationToken);

    private async Task<Result<string>> DecideAsync(
        long userId,
        Func<SessionState, string?> refusalOf,
        CancellationToken cancellationToken)
    {
        var account = await identityDbContext.Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => new SessionState(user.LockoutEnd, user.SecurityStamp))
            .SingleOrDefaultAsync(cancellationToken);

        var refusal = account is null ? "no such user" : refusalOf(account);
        if (refusal is not null)
        {
            logger.LogWarning("Session refused for user {UserId}: {Reason}", userId, refusal);
            return Result.Unauthorized();
        }

        return Result.Success(SessionStamp.Of(account!.SecurityStamp));
    }

    private static string? StartRefusal(SessionState account) =>
        AccountLock.IsDeactivated(account.LockoutEnd) ? "locked by an administrator" : null;

    /// <summary>
    /// A null stamp passes: renewal checked the refresh token before, and stores only over that one, so a sign-out
    /// since, which clears it, stops the renewal there.
    /// </summary>
    private static string? RenewRefusal(SessionState account, string? sessionStamp) =>
        StartRefusal(account) ?? (SessionStamp.Matches(sessionStamp, account.SecurityStamp) ? null : "session ended");

    private sealed record SessionState(DateTimeOffset? LockoutEnd, string? SecurityStamp);
}
