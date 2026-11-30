using System.Linq.Expressions;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Identity.Authorization.Data;

/// <summary>
/// Default implementation of <see cref="IAuthorizationDataProvider"/> that uses the user manager and identity database context.
/// </summary>
/// <param name="userManager">The user manager.</param>
/// <param name="identityDbContext">The identity database context.</param>
/// <param name="dateTimeProvider">The date time provider.</param>
/// <param name="logger">The logger.</param>
internal sealed class DefaultAuthorizationDataProvider(
    UserManager<AppUser> userManager,
    AppIdentityDbContext identityDbContext,
    IDateTimeProvider dateTimeProvider,
    ILogger<DefaultAuthorizationDataProvider> logger) : IAuthorizationDataProvider
{
    /// <inheritdoc />
    public async Task<Result<AuthorizationData>> GetAuthorizationDataAsync(
        long userId,
        long tenantId,
        CancellationToken cancellationToken,
        long? actorUserId = null)
    {
        var utcNow = dateTimeProvider.Now.UtcDateTime;

        try
        {
            var user = await userManager.FindByIdAsync(userId.ToString());
            if (user is null)
            {
                var anonymousData = AuthorizationData.ForAuthenticatedUser(
                    userId: userId.ToString(),
                    tenantId: tenantId,
                    roles: [],
                    permissions: []
                    );

                return Result.Success(anonymousData);
            }

            if (!IsUserInAuthorizationTenantScope(user, tenantId))
            {
                var assumed = IsAssumeTenantSession(user.Id, actorUserId, user.TenantId, tenantId)
                    && await UserHasPlatformAdminRoleAsync(user.Id, cancellationToken);
                if (!assumed)
                {
                    logger.LogWarning(
                        "Blocked authorization data request for user {UserId} with mismatched tenant scope {TenantId}. User belongs to tenant {UserTenantId}.",
                        userId,
                        tenantId,
                        user.TenantId);
                    return Result.Forbidden("User does not belong to the requested tenant.");
                }
            }

            return await ReadRolesAsync(identityDbContext, new(userId, tenantId, utcNow), cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error getting user permissions info for user {UserId}", userId);
            return Result.Error("Failed to get user permissions info from the identity store");
        }
    }

    internal sealed record RoleLookup(long UserId, long TenantId, DateTime UtcNow);

    internal static async Task<AuthorizationData> ReadRolesAsync(AppIdentityDbContext db, RoleLookup lookup, CancellationToken ct)
    {
        var ids = db.UserRoles.Where(r => r.UserId == lookup.UserId).Select(r => r.RoleId);
        var roles = await db.Roles.Where(r => r.IsActive && ids.Contains(r.Id))
            .Where(IsRoleInAuthorizationScope(lookup.TenantId))
            .Include(r => r.RolePermissions.Where(p => p.IsActive && (p.ExpiresAt == null || p.ExpiresAt > lookup.UtcNow)))
            .ThenInclude(p => p.Permission).AsSplitQuery().AsNoTracking().ToListAsync(ct);
        var names = roles.Where(IsNotBorrowingAnAdminRoleName).Select(r => r.Name!).ToArray();
        var permissions = roles.SelectMany(r => r.RolePermissions.Select(p => p.Permission.Name)
            .Where(name => RoleGrantCeiling.GrantsOnRead(r, name))).Distinct().ToArray();
        return AuthorizationData.ForAuthenticatedUser(lookup.UserId.ToString(), lookup.TenantId,
            roles: names, permissions: permissions, expiresAt: EarliestPermissionExpiry(roles)) with
        { LocalUserId = lookup.UserId };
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
