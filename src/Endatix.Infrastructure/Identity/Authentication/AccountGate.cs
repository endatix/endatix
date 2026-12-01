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
            .Select(user => new { user.LockoutEnd, user.SecurityStamp })
            .SingleOrDefaultAsync(cancellationToken);

        var refusal = account switch
        {
            null => "no such user",
            _ when AccountLock.IsDeactivated(account.LockoutEnd) => "locked by an administrator",
            _ when !SessionStamp.Matches(sessionStamp, account.SecurityStamp) => "session ended",
            _ => null,
        };

        if (refusal is not null)
        {
            logger.LogWarning("Session refused for user {UserId}: {Reason}", userId, refusal);
            return Result.Unauthorized();
        }

        return Result.Success(SessionStamp.Of(account!.SecurityStamp));
    }
}
