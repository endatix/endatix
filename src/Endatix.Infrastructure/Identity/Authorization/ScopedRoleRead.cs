using Endatix.Infrastructure.Identity.Authorization.Data;
using Endatix.Infrastructure.Identity.Services;

namespace Endatix.Infrastructure.Identity.Authorization;

/// <summary>
/// Reads roles by name the way every access read does: the tenant's own roles and the built-in system rows only,
/// Admin and PlatformAdmin names only from a built-in row, and platform permissions only from a built-in row.
/// </summary>
internal static class ScopedRoleRead
{
    /// <summary>Active roles with one of the normalized names, from the tenant or a built-in system row.</summary>
    public static IQueryable<AppRole> InTenantScope(
        this IQueryable<AppRole> roles,
        IReadOnlyCollection<string> normalizedRoleNames,
        long tenantId) =>
        roles
            .Where(role => role.IsActive && normalizedRoleNames.Contains(role.NormalizedName!))
            .Where(DefaultAuthorizationDataProvider.IsRoleInAuthorizationScope(tenantId));

    /// <summary>The role names access may carry: an Admin or PlatformAdmin name only from a built-in row.</summary>
    public static string[] GrantedRoleNames(IEnumerable<AppRole> roles) =>
        roles
            .Where(DefaultAuthorizationDataProvider.IsNotBorrowingAnAdminRoleName)
            .Where(role => role.Name is not null)
            .Select(role => role.Name!)
            .Distinct()
            .ToArray();

    /// <summary>
    /// The active permissions the roles grant when access is read, and the next time that set changes: the earliest
    /// time a permission is lost, which is when its last grant ends (never, when any grant of it has no deadline).
    /// </summary>
    public static (string[] Names, DateTime? ExpiresAt) GrantedPermissions(IEnumerable<AppRole> rolesWithPermissions, DateTime now)
    {
        var byPermission = rolesWithPermissions
            .SelectMany(role => role.RolePermissions
                .Where(grant => grant.IsActive && !grant.IsDeleted &&
                    (grant.ExpiresAt == null || grant.ExpiresAt > now) &&
                    !string.IsNullOrEmpty(grant.Permission?.Name) &&
                    RoleGrantCeiling.GrantsOnRead(role, grant.Permission.Name)))
            .GroupBy(grant => grant.Permission.Name)
            .Select(grants => (Name: grants.Key, LostAt: grants.Any(grant => grant.ExpiresAt == null) ? null : grants.Max(grant => grant.ExpiresAt)))
            .ToArray();
        return (byPermission.Select(permission => permission.Name).ToArray(),
            byPermission.Min(permission => permission.LostAt));
    }
}
