using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Identity.Authorization.Data;

/// <summary>
/// Default implementation of <see cref="IAuthorizationDataProvider"/> that reads the identity database context.
/// </summary>
/// <param name="identityDbContext">The identity database context.</param>
/// <param name="dateTimeProvider">The date time provider.</param>
/// <param name="logger">The logger.</param>
internal sealed class DefaultAuthorizationDataProvider(
    AppIdentityDbContext identityDbContext,
    IDateTimeProvider dateTimeProvider,
    ILogger<DefaultAuthorizationDataProvider> logger) : IAuthorizationDataProvider
{
    /// <inheritdoc />
    public async Task<Result<AuthorizationData>> GetAuthorizationDataAsync(
        long userId,
        long tenantId,
        CancellationToken cancellationToken,
        long? actorUserId = null,
        string? sessionStamp = null)
    {
        var data = await ReadSessionAsync(new(userId, tenantId, actorUserId) { SessionStamp = sessionStamp }, cancellationToken);
        return data.IsSuccess ? Result.Success(data.Value with { VerifiedAssumption = null }) : data;
    }

    internal readonly record struct Session(long UserId, long TenantId, long? Actor)
    {
        internal bool MalformedActor { get; init; }
        internal string? SessionStamp { get; init; }
        internal bool PresentsActor => Actor.HasValue || MalformedActor;

        internal AuthorizationData Bind(AuthorizationData data, VerifiedAssumption? proof) =>
            data with { VerifiedAssumption = proof, UnverifiedActor = PresentsActor && proof is null };
    }

    internal async Task<Result<AuthorizationData>> ReadSessionAsync(Session session, CancellationToken cancellationToken)
    {
        try
        {
            var user = await identityDbContext.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == session.UserId, cancellationToken);
            if (IsRefused(user, session.SessionStamp, out var reason))
            {
                logger.LogWarning("Request refused for user {UserId}: {Reason}", session.UserId, reason);
                return Result.Success(session.Bind(AuthorizationData.ForRefusedAccount(session.UserId.ToString(), session.TenantId), null));
            }
            var membership = await VerifyScopeAsync(user, session, cancellationToken);
            return membership.IsSuccess
                ? Result.Success(session.Bind(ToData(session, await RolesAsync(session, cancellationToken)), membership.Value))
                : membership.ToErrorResult<AuthorizationData>();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Error getting user permissions info for user {UserId}", session.UserId);
            return Result.Unavailable("Failed to get user permissions info from the identity store");
        }
    }

    /// <summary>
    /// Whether the account may no longer use this session: deleted, locked by an administrator, or changed since the
    /// token was issued. Read from the row already loaded.
    /// </summary>
    private static bool IsRefused([NotNullWhen(false)] AppUser? user, string? sessionStamp, out string? reason)
    {
        reason = user is null ? "no such user" : SessionRefusal.Reason(user.LockoutEnd, user.SecurityStamp, sessionStamp);
        return reason is not null;
    }

    private Task<List<AppRole>> RolesAsync(Session session, CancellationToken ct)
    {
        var utcNow = dateTimeProvider.Now.UtcDateTime;
        var ids = identityDbContext.UserRoles.Where(ur => ur.UserId == session.UserId).Select(ur => ur.RoleId);
        return identityDbContext.Roles.Where(r => r.IsActive && ids.Contains(r.Id))
            .Where(IsRoleInAuthorizationScope(session.TenantId))
            .Include(r => r.RolePermissions.Where(rp => rp.IsActive && (rp.ExpiresAt == null || rp.ExpiresAt > utcNow)))
            .ThenInclude(rp => rp.Permission)
            .AsSplitQuery().AsNoTracking().ToListAsync(ct);
    }

    private static AuthorizationData ToData(Session session, List<AppRole> roles)
    {
        var names = roles.Where(IsNotBorrowingAnAdminRoleName).Select(r => r.Name!).ToArray();
        var permissions = roles.SelectMany(r => r.RolePermissions.Select(rp => rp.Permission.Name)
            .Where(name => RoleGrantCeiling.GrantsOnRead(r, name))).Distinct().ToArray();
        return AuthorizationData.ForAuthenticatedUser(session.UserId.ToString(), session.TenantId, names, permissions,
            expiresAt: EarliestPermissionExpiry(roles));
    }

    private async Task<Result<VerifiedAssumption?>> VerifyScopeAsync(AppUser user, Session session, CancellationToken ct)
    {
        if (IsUserInAuthorizationTenantScope(user, session.TenantId))
        {
            return Result<VerifiedAssumption?>.Success(null);
        }
        if (!session.MalformedActor && IsAssumeTenantSession(user.Id, session.Actor, user.TenantId, session.TenantId) && await UserHasPlatformAdminRoleAsync(user.Id, ct))
        {
            return Result.Success<VerifiedAssumption?>(new(user.Id, user.TenantId));
        }
        logger.LogWarning("Blocked authorization for user {UserId} outside tenant scope {TenantId}.", user.Id, session.TenantId);
        return Result.Forbidden("User does not belong to the requested tenant.");
    }

    /// <summary>When the first of the loaded permissions lapses, so the cache stops serving them; default when none expires.</summary>
    private static DateTime EarliestPermissionExpiry(List<AppRole> roles) =>
        roles.SelectMany(role => role.RolePermissions).Min(rolePermission => rolePermission.ExpiresAt) ?? default;

    /// <summary>
    /// Admin and PlatformAdmin grant everything by name downstream (<see cref="AuthorizationData.IsAdmin"/>), so only
    /// the built-in system rows may carry those names into the authorization data. A tenant role that borrows one
    /// keeps its permissions but not the name.
    /// </summary>
    internal static bool IsNotBorrowingAnAdminRoleName(AppRole role) =>
        !BuiltInAdminRoles.HasAdminName(role.Name) || BuiltInAdminRoles.IsBuiltInAdminRole(role);

    internal static Expression<Func<AppRole, bool>> IsRoleInAuthorizationScope(long tenantId)
    {
        return role => role.TenantId == tenantId || (role.IsSystemDefined && role.TenantId <= 0);
    }

    internal static bool IsUserInAuthorizationTenantScope(AppUser user, long tenantId)
    {
        return user.TenantId == tenantId;
    }

    internal static bool IsAssumeTenantSession(long userId, long? actorUserId, long homeTenantId, long requestedTenantId)
    {
        return actorUserId is long actorId
            && actorId == userId
            && userId > 0
            && homeTenantId > 0
            && requestedTenantId > 0
            && homeTenantId != requestedTenantId;
    }

    private async Task<bool> UserHasPlatformAdminRoleAsync(long userId, CancellationToken cancellationToken)
    {
        var platformAdminRoleName = SystemRole.PlatformAdmin.Name;
        return await identityDbContext.UserRoles
            .Where(userRole => userRole.UserId == userId)
            .Join(
                identityDbContext.Roles,
                userRole => userRole.RoleId,
                role => role.Id,
                (_, role) => role)
            .AnyAsync(
                role => role.IsActive && role.IsSystemDefined && role.TenantId <= 0 && role.Name == platformAdminRoleName,
                cancellationToken);
    }
}
