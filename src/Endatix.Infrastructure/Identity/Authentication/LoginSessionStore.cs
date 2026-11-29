using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity.Authentication;

internal sealed class LoginSessionStore(AppIdentityDbContext db, IPasswordHasher<AppUser> hasher) : ILoginSessionStore
{
    public Task<AppUser?> FindUserAsync(long id, CancellationToken ct) =>
        db.Users.SingleOrDefaultAsync(user => user.Id == id, ct);

    public async Task<bool> StartAsync(AppUser user, LoginSession session, CancellationToken ct)
    {
        user.LastLoginAt = DateTimeOffset.UtcNow;
        return await InsertAsync(user, session, ct);
    }

    public async Task<bool> ConsumeLegacyAsync(AppUser user, string credential, LoginSession session, CancellationToken ct)
    {
        if (user.RefreshTokenHash is null || user.RefreshTokenExpireAt is not DateTime expires || expires <= DateTime.UtcNow)
        {
            return false;
        }

        if (hasher.VerifyHashedPassword(user, user.RefreshTokenHash, credential) == PasswordVerificationResult.Failed)
        {
            return false;
        }

        user.RefreshTokenHash = null;
        user.RefreshTokenExpireAt = null;
        // Old Identity writers also check this stamp; a stale full-row save must not restore the credential.
        user.ConcurrencyStamp = Guid.NewGuid().ToString();
        return await InsertAsync(user, session, ct);
    }

    private async Task<bool> InsertAsync(AppUser user, LoginSession session, CancellationToken ct)
    {
        db.LoginSessions.Add(session);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(user).State = EntityState.Detached;
            db.Entry(session).State = EntityState.Detached;
            return false;
        }
    }

    public Task<int> RotateAsync(AccessTokenSession source, string previous, TokenDto refresh, CancellationToken ct)
    {
        var digest = LoginSession.Digest(previous);
        var replacement = LoginSession.Digest(refresh.Token);
        return Active(source).Where(row => row.RefreshHash == digest)
            .ExecuteUpdateAsync(update => update
                .SetProperty(row => row.RefreshHash, replacement)
                .SetProperty(row => row.ExpiresAt, refresh.ExpireAt)
                .SetProperty(row => row.LastUsedAt, DateTime.UtcNow), ct);
    }

    public Task<int> TransitionAsync(AccessTokenSession source, AccessTokenIssueOptions target, TokenDto refresh, CancellationToken ct)
    {
        var replacement = LoginSession.Digest(refresh.Token);
        return Active(source).ExecuteUpdateAsync(update => update
            .SetProperty(row => row.ContextId, target.Binding!.ContextId)
            .SetProperty(row => row.TenantId, target.TenantId)
            .SetProperty(row => row.ActorUserId, target.ActorUserId)
            .SetProperty(row => row.RefreshHash, replacement)
            .SetProperty(row => row.ExpiresAt, refresh.ExpireAt)
            .SetProperty(row => row.LastUsedAt, DateTime.UtcNow), ct);
    }

    public Task<int> RevokeAsync(AccessTokenSession source, CancellationToken ct) =>
        Active(source).ExecuteUpdateAsync(update => update.SetProperty(row => row.RevokedAt, DateTime.UtcNow), ct);

    private IQueryable<LoginSession> Active(AccessTokenSession source)
    {
        var binding = source.Binding!;
        return db.LoginSessions.Where(row => row.Id == binding.SessionId && row.ContextId == binding.ContextId
            && row.ClientId == binding.ClientId && row.UserId == source.UserId && row.TenantId == source.TenantId
            && row.ActorUserId == source.ActorUserId && row.RevokedAt == null && row.ExpiresAt > DateTime.UtcNow
            && db.Users.Any(user => user.Id == row.UserId && user.TenantId == row.HomeTenantId));
    }
}
