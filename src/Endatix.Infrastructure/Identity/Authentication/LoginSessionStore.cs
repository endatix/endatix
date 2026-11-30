using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity.Authentication;

internal sealed class LoginSessionStore(AppIdentityDbContext db, IPasswordHasher<AppUser> hasher, TransitionSessionWriter writer) : ILoginSessionStore
{
    public Task<AppUser?> FindUserAsync(long id, CancellationToken ct) =>
        db.Users.SingleOrDefaultAsync(user => user.Id == id, ct);

    public async Task<bool> StartAsync(AppUser user, LoginSession session, CancellationToken ct)
    {
        user.LastLoginAt = DateTimeOffset.UtcNow;
        return await InsertAsync(user, session, ct);
    }

    public async Task<bool> ConsumeLegacyAsync(AppUser user, RefreshExchange exchange, CancellationToken ct)
    {
        if (user.RefreshTokenHash is null || user.RefreshTokenExpireAt is not DateTime expires || expires <= DateTime.UtcNow)
        {
            return false;
        }

        if (hasher.VerifyHashedPassword(user, user.RefreshTokenHash, exchange.Presented) == PasswordVerificationResult.Failed)
        {
            return false;
        }

        user.RefreshTokenHash = null;
        user.RefreshTokenExpireAt = null;
        // Old Identity writers also check this stamp; a stale full-row save must not restore the credential.
        user.ConcurrencyStamp = Guid.NewGuid().ToString();
        var session = LoginSession.Start(user, exchange.Destination.Binding!, exchange.Replacement);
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

    public Task<int> RotateAsync(RefreshExchange exchange, CancellationToken ct)
    {
        var refresh = exchange.Replacement;
        var digest = LoginSession.Digest(exchange.Presented, exchange.ApprovedScopeText);
        var replacement = LoginSession.Digest(refresh.Token, exchange.ApprovedScopeText);
        var current = Active(exchange.Source).Where(row => row.RefreshHash == digest);
        if (exchange.ApprovedScopeText is { } approved)
        {
            current = current.Where(row => row.ReviewedGrant != null && row.ReviewedGrant.ApprovedScopeText == approved);
        }

        return current.ExecuteUpdateAsync(update => update
                .SetProperty(row => row.RefreshHash, replacement)
                .SetProperty(row => row.ExpiresAt, refresh.ExpireAt)
                .SetProperty(row => row.LastUsedAt, DateTime.UtcNow), ct);
    }

    public async Task<Result> TransitionAsync(TenantTransition transition, TokenDto refresh, CancellationToken ct)
    {
        if (!await writer.OpenAsync(ct))
        {
            return Result.Unavailable(TransitionSessionWriter.UNAVAILABLE);
        }

        var changed = await ChangeContextAsync(transition, refresh, ct);
        if (changed != 1)
        {
            return Result.Invalid(new ValidationError("The supplied refresh token is invalid!"));
        }

        writer.RecordWrite(transition.Destination.Binding!);
        return Result.Success();
    }

    private Task<int> ChangeContextAsync(TenantTransition transition, TokenDto refresh, CancellationToken ct)
    {
        var replacement = LoginSession.Digest(refresh.Token);
        var target = transition.Destination;
        return Active(transition.Source, writer.Current!)
            .ExecuteUpdateAsync(update => update
            .SetProperty(row => row.ContextId, target.Binding!.ContextId)
            .SetProperty(row => row.TenantId, target.TenantId)
            .SetProperty(row => row.ActorUserId, target.ActorUserId)
            .SetProperty(row => row.RefreshHash, replacement)
            .SetProperty(row => row.ExpiresAt, refresh.ExpireAt)
            .SetProperty(row => row.LastUsedAt, DateTime.UtcNow), ct);
    }

    public Task<int> RevokeAsync(AccessTokenSession source, CancellationToken ct) =>
        Active(source).ExecuteUpdateAsync(update => update.SetProperty(row => row.RevokedAt, DateTime.UtcNow), ct);

    private IQueryable<LoginSession> Active(AccessTokenSession source) => Active(source, db);

    internal static Task<bool> IsActiveHomeLoginAsync((AccessTokenSession Source, DateTimeOffset Now) check, AppIdentityDbContext context, CancellationToken ct)
    {
        var (source, now) = check;
        if (source is not { Binding: not null, ActorUserId: null, TenantId: > 0, UserId: > 0 })
        {
            return Task.FromResult(false);
        }
        var cutoff = now.UtcDateTime;
        return Bound(source, context).AnyAsync(row => row.ExpiresAt > cutoff && row.HomeTenantId == source.TenantId
            && context.Users.Any(user => user.Id == row.UserId && user.AuthProvider == AuthProviders.Endatix
                && user.EmailConfirmed && (!user.LockoutEnabled || user.LockoutEnd == null || user.LockoutEnd <= now)), ct);
    }

    private static IQueryable<LoginSession> Active(AccessTokenSession source, AppIdentityDbContext context) =>
        Bound(source, context).Where(row => row.ExpiresAt > DateTime.UtcNow);

    private static IQueryable<LoginSession> Bound(AccessTokenSession source, AppIdentityDbContext context)
    {
        var binding = source.Binding!;
        return context.LoginSessions.Where(row => row.Id == binding.SessionId && row.ContextId == binding.ContextId
            && row.ClientId == binding.ClientId && row.UserId == source.UserId && row.TenantId == source.TenantId
            && row.ActorUserId == source.ActorUserId && row.RevokedAt == null
            && context.Users.Any(user => user.Id == row.UserId && user.TenantId == row.HomeTenantId));
    }
}
