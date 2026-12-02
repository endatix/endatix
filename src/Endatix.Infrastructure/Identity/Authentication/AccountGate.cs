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
    public async Task<Result<string>> CanContinueAsync(long userId, string? sessionStamp, CancellationToken cancellationToken)
    {
        var account = await identityDbContext.Users
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => new SessionState(user.LockoutEnd, user.SecurityStamp, user.RefreshTokenHash, user.RefreshTokenExpireAt))
            .SingleOrDefaultAsync(cancellationToken);

        var refusal = account is null ? "no such user" : Refusal(account, sessionStamp);
        if (refusal is not null)
        {
            logger.LogWarning("Session refused for user {UserId}: {Reason}", userId, refusal);
            return Result.Unauthorized();
        }

        return Result.Success(SessionStamp.Of(account!.SecurityStamp));
    }

    private static string? Refusal(SessionState account, string? sessionStamp)
    {
        if (AccountLock.IsDeactivated(account.LockoutEnd))
        {
            return "locked by an administrator";
        }

        if (!SessionStamp.Matches(sessionStamp, account.SecurityStamp))
        {
            return "session ended";
        }

        // Sign-out rotates the stamp, so it ends every stamped session. A token from before sessions carried a stamp
        // continues only while the user holds a live refresh token.
        var signedIn = account.RefreshTokenHash is not null && account.RefreshTokenExpireAt >= DateTime.UtcNow;
        return sessionStamp is not null || signedIn ? null : "signed out";
    }

    private sealed record SessionState(
        DateTimeOffset? LockoutEnd,
        string? SecurityStamp,
        string? RefreshTokenHash,
        DateTime? RefreshTokenExpireAt);
}
