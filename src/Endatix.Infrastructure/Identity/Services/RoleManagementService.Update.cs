using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity.Services;

public sealed partial class RoleManagementService
{
    private async Task<Result<string>> SaveRoleUpdateAsync(AppRole role, List<Permission> permissions, CancellationToken cancellationToken)
    {
        role.ConcurrencyStamp = Guid.NewGuid().ToString();
        await ReconcileGrantsAsync(role.Id, permissions.Select(permission => permission.Id).ToHashSet(), cancellationToken);

        try
        {
            await _identityDbContext.SaveChangesAsync(cancellationToken);
            return Result<string>.Success(role.Id.ToString());
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result<string>.Conflict(ROLE_CHANGED_MESSAGE);
        }
    }

    /// <summary>
    /// Keeps each requested grant the role still holds, with its deadline, and replaces the rest. A deleted row is not a
    /// held grant: one row per role and permission, so it is removed and, when requested, granted afresh.
    /// </summary>
    private async Task ReconcileGrantsAsync(long roleId, HashSet<long> requestedIds, CancellationToken cancellationToken)
    {
        var stored = await _identityDbContext.RolePermissions.Where(grant => grant.RoleId == roleId)
            .ToListAsync(cancellationToken);
        var kept = stored.Where(grant => !grant.IsDeleted && requestedIds.Contains(grant.PermissionId)).ToList();
        _identityDbContext.RolePermissions.RemoveRange(stored.Except(kept));
        var newIds = requestedIds.Except(kept.Select(grant => grant.PermissionId));
        _identityDbContext.RolePermissions.AddRange(newIds.Select(id => new RolePermission(roleId, id)));
    }
}
