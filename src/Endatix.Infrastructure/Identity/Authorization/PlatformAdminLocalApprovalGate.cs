using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity.Authorization;

/// <summary>
/// Strips PlatformAdmin role and its permissions when local approval is missing.
/// </summary>
internal sealed class PlatformAdminLocalApprovalGate(
    AppIdentityDbContext identityDbContext,
    ILookupNormalizer keyNormalizer,
    IDateTimeProvider clock) : IPlatformAdminLocalApprovalGate
{
    /// <inheritdoc />
    public async Task<MappedRoleGrants> ApplyAsync(
        long tenantId,
        string authProvider,
        string externalSubjectId,
        long? userId,
        MappedRoleGrants mapped,
        CancellationToken cancellationToken)
    {
        if (!mapped.Roles.Any(SystemRole.IsPlatformAdminRoleName))
        {
            return mapped;
        }

        var hasLocalApproval = await HasLocalPlatformAdminApprovalAsync(
            tenantId,
            authProvider,
            externalSubjectId,
            userId,
            cancellationToken);

        if (hasLocalApproval)
        {
            return mapped;
        }

        var filteredRoles = ExcludePlatformAdminRole(mapped.Roles);
        return filteredRoles.Length == 0
            ? new MappedRoleGrants([], [], ExpiresAt: null)
            : await ResolvePermissionsForRolesAsync(filteredRoles, tenantId, cancellationToken);
    }

    /// <summary>Local approval is the built-in PlatformAdmin row assigned to the user.</summary>
    private async Task<bool> HasLocalPlatformAdminApprovalAsync(
        long tenantId,
        string authProvider,
        string externalSubjectId,
        long? userId,
        CancellationToken cancellationToken)
    {
        var normalizedPlatformAdminRoleName = keyNormalizer.NormalizeName(SystemRole.PlatformAdmin.Name);

        if (userId is not null)
        {
            return await identityDbContext.UserRoles
                .AsNoTracking()
                .Where(userRole => userRole.UserId == userId.Value)
                .Join(
                    identityDbContext.Roles.AsNoTracking(),
                    userRole => userRole.RoleId,
                    role => role.Id,
                    (_, role) => role)
                .AnyAsync(role =>
                    role.IsActive &&
                    role.IsSystemDefined &&
                    role.TenantId <= 0 &&
                    role.NormalizedName == normalizedPlatformAdminRoleName,
                    cancellationToken);
        }

        return await (
            from user in identityDbContext.Users.AsNoTracking()
            join userRole in identityDbContext.UserRoles.AsNoTracking() on user.Id equals userRole.UserId
            join role in identityDbContext.Roles.AsNoTracking() on userRole.RoleId equals role.Id
            where user.TenantId == tenantId
                && user.AuthProvider == authProvider
                && user.ExternalSubjectId == externalSubjectId
                && role.IsActive
                && role.IsSystemDefined
                && role.TenantId <= 0
                && role.NormalizedName == normalizedPlatformAdminRoleName
            select user.Id)
            .AnyAsync(cancellationToken);
    }

    /// <summary>
    /// The permissions the remaining roles grant, read as every access read does: the tenant's own roles and the
    /// built-in system rows only, with platform permissions only from a built-in row.
    /// </summary>
    private async Task<MappedRoleGrants> ResolvePermissionsForRolesAsync(
        string[] roleNames,
        long tenantId,
        CancellationToken cancellationToken)
    {
        var normalizedRoleNames = roleNames
            .Select(role => keyNormalizer.NormalizeName(role))
            .ToArray();

        var roles = await identityDbContext.Roles
            .AsNoTracking()
            .InTenantScope(normalizedRoleNames, tenantId)
            .Include(role => role.RolePermissions)
                .ThenInclude(rolePermission => rolePermission.Permission)
            .AsSplitQuery()
            .ToListAsync(cancellationToken);

        var (permissions, expiresAt) = ScopedRoleRead.GrantedPermissions(roles, clock.Now.UtcDateTime);
        return new MappedRoleGrants(ScopedRoleRead.GrantedRoleNames(roles), permissions, expiresAt);
    }

    private static string[] ExcludePlatformAdminRole(string[] roles)
    {
        return roles
            .Where(role => !SystemRole.IsPlatformAdminRoleName(role))
            .ToArray();
    }
}
