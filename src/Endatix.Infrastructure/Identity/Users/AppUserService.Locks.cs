using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity.Authentication;

namespace Endatix.Infrastructure.Identity.Users;

public sealed partial class AppUserService
{
    /// <inheritdoc />
    public async Task<Result> LockoutUserAsync(long userId, CancellationToken cancellationToken = default)
    {
        if (userId <= 0)
        {
            return Result.NotFound();
        }

        if (IsCurrentUser(userId))
        {
            return Result.Forbidden(SELF_LOCKOUT_FORBIDDEN_MESSAGE);
        }

        var tenantId = tenantContext.TenantId;
        var user = await FindCurrentTenantUserAsync(userId, tenantId, cancellationToken);
        if (user is null)
        {
            return Result.NotFound();
        }

        var accessGuard = await EnsureCallerCoversUserAccessAsync(user, cancellationToken);
        if (!accessGuard.IsSuccess)
        {
            return accessGuard;
        }

        // One transaction: the lock, the new stamp, the cleared refresh token and the event land together or not at all.
        var lockResult = await SaveEndingSessionsAsync(user, Lock, (tenant, actorUserId, occurredAt) =>
            tenant.RaiseUserLockedOut(actorUserId, user.Id, occurredAt), cancellationToken);
        if (!lockResult.IsSuccess)
        {
            return lockResult;
        }

        await authorizationCache.InvalidateAsync(user.Id.ToString(), tenantId, cancellationToken);
        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> UnlockUserAsync(long userId, CancellationToken cancellationToken = default)
    {
        if (userId <= 0)
        {
            return Result.NotFound();
        }

        var tenantId = tenantContext.TenantId;
        var user = await FindCurrentTenantUserAsync(userId, tenantId, cancellationToken);
        if (user is null)
        {
            return Result.NotFound();
        }

        var accessGuard = await EnsureCallerCoversUserAccessAsync(user, cancellationToken);
        if (!accessGuard.IsSuccess)
        {
            return accessGuard;
        }

        // Sessions from before the lock stay ended after the unlock. One transaction, so a failure leaves the account
        // locked and records nothing.
        var unlockResult = await SaveEndingSessionsAsync(user, Unlock, (tenant, actorUserId, occurredAt) =>
            tenant.RaiseUserUnlocked(actorUserId, user.Id, occurredAt), cancellationToken);
        if (!unlockResult.IsSuccess)
        {
            return unlockResult;
        }

        await authorizationCache.InvalidateAsync(user.Id.ToString(), tenantId, cancellationToken);
        return Result.Success();
    }

    private static void Lock(AppUser user)
    {
        user.LockoutEnabled = true;
        user.LockoutEnd = DateTimeOffset.MaxValue;
    }

    private static void Unlock(AppUser user)
    {
        user.LockoutEnd = null;
        user.AccessFailedCount = 0;
    }

    /// <summary>
    /// Applies <paramref name="change"/> to the tracked user, then saves it with a new stamp and no refresh token, so
    /// every session ends in the same save as the change. When the change moves the lockout, <paramref name="record"/>
    /// raises the event on the current tenant with the acting user and the time of the request; a repeated lock or
    /// unlock still ends sessions but records nothing. Both stores write in one transaction, so the change and its
    /// outbox row commit together.
    /// </summary>
    private async Task<Result> SaveEndingSessionsAsync(
        AppUser user,
        Action<AppUser> change,
        Action<Tenant, long, DateTime> record,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var currentUserId))
        {
            return Result.Unauthorized();
        }

        // The acting administrator of an assumed session (act), else the caller, as the session's claims name them.
        var actorUserId = userContext.GetActorUserId() ?? currentUserId;
        var requestedAt = dateTimeProvider.UtcNow.UtcDateTime;
        return await new IdentityAppTransaction(identityDbContext, appDbContext).RunAsync(
            new IdentityAppWork<Result>(
                () => SaveAndRecordAsync(user.Id, change, tenant => record(tenant, actorUserId, requestedAt), cancellationToken),
                result => result.IsSuccess),
            cancellationToken);
    }

    /// <summary>
    /// One attempt: reads the user inside the transaction, changes and saves it, then records the event on the current
    /// tenant when the lockout moved. A rerun after a commit whose reply was lost finds the change already made, so it
    /// records nothing again.
    /// </summary>
    private async Task<Result> SaveAndRecordAsync(
        long userId,
        Action<AppUser> change,
        Action<Tenant> record,
        CancellationToken cancellationToken)
    {
        // The guards read the user before the transaction began; read it again inside it, on every attempt.
        identityDbContext.ChangeTracker.Clear();
        var user = await identityDbContext.Users.FindAsync([userId], cancellationToken);
        var tenant = await appDbContext.Set<Tenant>().FindAsync([tenantContext.TenantId], cancellationToken);
        if (user is null || tenant is null)
        {
            return Result.NotFound();
        }

        var lockoutEnd = user.LockoutEnd;
        change(user);
        var saved = await RefreshSession.EndWithAsync(user, () => userManager.UpdateSecurityStampAsync(user));
        if (!saved.Succeeded)
        {
            return ToErrorResult(saved);
        }

        if (LockState(user.LockoutEnd) != LockState(lockoutEnd))
        {
            record(tenant);
            await appDbContext.SaveChangesAsync(cancellationToken);
        }

        return Result.Success();
    }

    /// <summary>
    /// The lockout as a lock or unlock changes it. An administrator's lock reads back from PostgreSQL a little under
    /// <see cref="DateTimeOffset.MaxValue"/>, so every such end counts as one value.
    /// </summary>
    private static DateTimeOffset? LockState(DateTimeOffset? lockoutEnd) =>
        AccountLock.IsDeactivated(lockoutEnd) ? AccountLock.DeactivatedFrom : lockoutEnd;
}
