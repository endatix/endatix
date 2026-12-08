using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Endatix.Infrastructure.Identity.Authorization;

/// <summary>
/// Works out, from one save's tracked entries, which <see cref="AccessVersion"/> rows the save moves: the tenant each
/// changed access input belongs to, the system row for system roles and platform admins, and
/// <see cref="AccessVersion.ANY_TENANT_ID"/> for principals that carry no tenant.
/// </summary>
/// <remarks>
/// Collected before the save runs, because a deleted role or user takes its cascaded rows with it. A role, user role
/// or role permission whose tenant cannot be found moves the system row, which is never wrong, only broader. An
/// account change (sign-out, a password change, an administrator's lock or unlock) is frequent, so it moves only the
/// user's own tenant row, and <see cref="AccessVersion.ANY_TENANT_ID"/> only for an external user, whose sessions carry
/// no tenant. A platform admin's sessions in other tenants read the admin's own tenant row too
/// (<see cref="IAccessVersionStore.ReadAsync"/>), so no account change moves the system row.
/// </remarks>
internal sealed class AccessInputChanges(IReadOnlySet<long> usersAddedInTransaction)
{
    private readonly HashSet<long> _rows = [];
    private readonly HashSet<long> _rolePermissionRoleIds = [];
    private readonly List<(long UserId, long RoleId)> _userRoles = [];
    private readonly HashSet<long> _userRoleRoleIds = [];
    private readonly HashSet<long> _userIds = [];
    private readonly HashSet<long> _accountUserIds = [];
    private readonly HashSet<long> _trackedExternalUsers = [];
    private bool _movesAnyTenant;
    private readonly Dictionary<long, long> _trackedRoleTenants = [];
    private readonly Dictionary<long, long> _trackedUserTenants = [];

    /// <summary>Records one tracked entry of the save; entries of other entity types are ignored.</summary>
    public void Add(EntityEntry entry)
    {
        if (!entry.Metadata.IsAccessInput())
        {
            return;
        }

        if (entry.Entity is AppRole role)
        {
            AddRole(entry, role);
        }
        else if (entry.Entity is AppUser user)
        {
            AddUser(entry, user);
        }
        else if (IsChanged(entry))
        {
            AddOtherInput(entry.Entity);
        }
    }

    private void AddOtherInput(object entity)
    {
        switch (entity)
        {
            case IdentityUserRole<long> userRole:
                _userRoles.Add((userRole.UserId, userRole.RoleId));
                break;
            case RolePermission rolePermission:
                _rolePermissionRoleIds.Add(rolePermission.RoleId);
                _movesAnyTenant = true;
                break;
            default:
                // Permissions are global; an access input without a rule of its own is treated the same way.
                _rows.Add(AccessVersion.SYSTEM_TENANT_ID);
                _movesAnyTenant = true;
                break;
        }
    }

    /// <summary>The rows the save moves, looking up the tenants of the roles and users it touched.</summary>
    public IReadOnlyCollection<long> Resolve(AppIdentityDbContext db) =>
        WithAnyTenant(PrepareLookups() ? Apply(RoleFacts(db).ToList(), UserFacts(db).ToList()) : [.. _rows]);

    /// <inheritdoc cref="Resolve"/>
    public async Task<IReadOnlyCollection<long>> ResolveAsync(AppIdentityDbContext db, CancellationToken cancellationToken) =>
        WithAnyTenant(PrepareLookups()
            ? Apply(await RoleFacts(db).ToListAsync(cancellationToken), await UserFacts(db).ToListAsync(cancellationToken))
            : [.. _rows]);

    /// <summary>
    /// Judges user roles once the scan is done, since a new user and their roles come in any order within one save:
    /// a role granted to a user created in the same transaction (self-registration) cannot be in any cache yet.
    /// </summary>
    private bool PrepareLookups()
    {
        foreach (var (userId, roleId) in _userRoles.Where(userRole => !usersAddedInTransaction.Contains(userRole.UserId)))
        {
            _userIds.Add(userId);
            _userRoleRoleIds.Add(roleId);
        }

        _movesAnyTenant |= _userIds.Count > 0;
        _accountUserIds.ExceptWith(_userIds);
        return _rolePermissionRoleIds.Count > 0 || _userRoleRoleIds.Count > 0 || _userIds.Count > 0 || _accountUserIds.Count > 0;
    }

    private static bool IsChanged(EntityEntry entry) =>
        entry.State is EntityState.Added or EntityState.Deleted or EntityState.Modified;

    /// <summary>Remembers every tracked role's tenant for the lookups; a changed role moves its tenant (both, when moved).</summary>
    private void AddRole(EntityEntry entry, AppRole role)
    {
        _trackedRoleTenants[role.Id] = role.TenantId;
        if (!IsChanged(entry))
        {
            return;
        }

        _movesAnyTenant = true;
        _rows.Add(AccessVersion.RowFor(role.TenantId));
        if (entry.State == EntityState.Modified)
        {
            _rows.Add(AccessVersion.RowFor(entry.Property(nameof(AppRole.TenantId)).OriginalValue as long? ?? 0));
        }
    }

    /// <summary>
    /// A new user holds no token yet; a deleted user or one moved to another tenant does (both tenants move). A changed
    /// account stamp (sign-out, a password change) or an administrator's lock or unlock is an account change: it moves
    /// the user's own tenant row (and <see cref="AccessVersion.ANY_TENANT_ID"/> for an external user), so every instance
    /// reads the account again on the next request. A temporary lock after wrong passwords moves nothing: it does not
    /// end open sessions.
    /// </summary>
    private void AddUser(EntityEntry entry, AppUser user)
    {
        _trackedUserTenants[user.Id] = user.TenantId;
        if (user.IsExternal)
        {
            _trackedExternalUsers.Add(user.Id);
        }

        if (entry.State == EntityState.Deleted)
        {
            _userIds.Add(user.Id);
            return;
        }

        AddTenantMove(entry, user);
        if (IsValueChanged(entry, entry.Property(nameof(AppUser.SecurityStamp)))
            || IsDeactivationChanged(entry))
        {
            _accountUserIds.Add(user.Id);
        }
    }

    /// <summary>Whether the save locks or unlocks the account as an administrator does; a temporary lock is not one.</summary>
    private static bool IsDeactivationChanged(EntityEntry entry)
    {
        var lockoutEnd = entry.Property(nameof(AppUser.LockoutEnd));
        return IsValueChanged(entry, lockoutEnd)
            && AccountLock.IsDeactivated(lockoutEnd.OriginalValue as DateTimeOffset?) != AccountLock.IsDeactivated(lockoutEnd.CurrentValue as DateTimeOffset?);
    }

    /// <summary>The rows a change to one user's account moves: the user's tenant, and any-tenant for an external user.</summary>
    public static Task<IReadOnlyCollection<long>> RowsForUserAsync(AppIdentityDbContext db, long userId, CancellationToken cancellationToken)
    {
        var changes = new AccessInputChanges(new HashSet<long>());
        changes._accountUserIds.Add(userId);
        return changes.ResolveAsync(db, cancellationToken);
    }

    /// <summary>A user moved to another tenant holds tokens for the old one.</summary>
    private void AddTenantMove(EntityEntry entry, AppUser user)
    {
        var tenantId = entry.Property(nameof(AppUser.TenantId));
        if (IsValueChanged(entry, tenantId))
        {
            _userIds.Add(user.Id);
            _rows.Add(AccessVersion.RowFor((long)tenantId.OriginalValue!));
        }
    }

    /// <summary>Only a changed value counts: <c>UserManager.UpdateAsync</c> marks every column modified.</summary>
    private static bool IsValueChanged(EntityEntry entry, PropertyEntry property) =>
        entry.State == EntityState.Modified && property.IsModified && !Equals(property.OriginalValue, property.CurrentValue);

    private IQueryable<RoleFact> RoleFacts(AppIdentityDbContext db)
    {
        var roleIds = _rolePermissionRoleIds.Concat(_userRoleRoleIds).ToList();
        return db.Roles.AsNoTracking()
            .Where(role => roleIds.Contains(role.Id))
            .Select(role => new RoleFact(role.Id, role.TenantId, role.Name));
    }

    private IQueryable<UserFact> UserFacts(AppIdentityDbContext db)
    {
        var userIds = _userIds.Concat(_accountUserIds).ToList();
        var platformAdmin = SystemRole.PlatformAdmin.Name;
        var nativeProvider = AuthProviders.Endatix;
        return db.Users.AsNoTracking()
            .Where(user => userIds.Contains(user.Id))
            .Select(user => new UserFact(
                user.Id,
                user.TenantId,
                user.AuthProvider != nativeProvider,
                db.UserRoles.Any(userRole => userRole.UserId == user.Id
                    && db.Roles.Any(role => role.Id == userRole.RoleId && role.IsActive && role.Name == platformAdmin))));
    }

    private HashSet<long> Apply(List<RoleFact> roles, List<UserFact> users)
    {
        HashSet<long> rows = [.. _rows];
        foreach (var roleId in _rolePermissionRoleIds)
        {
            rows.Add(AccessVersion.RowFor(RoleTenant(roleId, roles)));
        }

        if (_userRoleRoleIds.Any(roleId => roles.Find(role => role.Id == roleId)?.Name == SystemRole.PlatformAdmin.Name))
        {
            rows.Add(AccessVersion.SYSTEM_TENANT_ID);
        }

        foreach (var userId in _userIds)
        {
            AddUserRows(rows, userId, users.Find(user => user.Id == userId));
        }

        foreach (var userId in _accountUserIds)
        {
            AddAccountRows(rows, userId, users.Find(user => user.Id == userId));
        }

        return rows;
    }

    /// <summary>
    /// Adds the any-tenant row when the change moves a role, permission or user role: principals without a tenant read
    /// roles by name and key on that row. Applied on both resolution paths; an account change alone never adds it here.
    /// </summary>
    private HashSet<long> WithAnyTenant(HashSet<long> rows)
    {
        if (_movesAnyTenant && rows.Count > 0)
        {
            rows.Add(AccessVersion.ANY_TENANT_ID);
        }

        return rows;
    }

    /// <summary>An account change: the user's own tenant row, and any-tenant for an external user.</summary>
    private void AddAccountRows(HashSet<long> rows, long userId, UserFact? stored)
    {
        if (stored is not null)
        {
            rows.Add(AccessVersion.RowFor(stored.TenantId));
        }

        if (_trackedUserTenants.TryGetValue(userId, out var tracked))
        {
            rows.Add(AccessVersion.RowFor(tracked));
        }

        if (stored?.IsExternal == true || _trackedExternalUsers.Contains(userId))
        {
            rows.Add(AccessVersion.ANY_TENANT_ID);
        }
    }

    /// <summary>
    /// A user's own sessions key on their tenant; a platform admin's assumed-tenant sessions key on other tenants and
    /// the system version, so a platform admin's change moves the system row too.
    /// </summary>
    private void AddUserRows(HashSet<long> rows, long userId, UserFact? stored)
    {
        if (stored is not null)
        {
            rows.Add(AccessVersion.RowFor(stored.TenantId));
        }

        if (_trackedUserTenants.TryGetValue(userId, out var tracked))
        {
            rows.Add(AccessVersion.RowFor(tracked));
        }

        if ((stored is null && !_trackedUserTenants.ContainsKey(userId)) || stored?.IsPlatformAdmin == true)
        {
            rows.Add(AccessVersion.SYSTEM_TENANT_ID);
        }
    }

    private long RoleTenant(long roleId, List<RoleFact> roles)
    {
        if (roles.Find(role => role.Id == roleId) is { } stored)
        {
            return stored.TenantId;
        }

        return _trackedRoleTenants.TryGetValue(roleId, out var tracked) ? tracked : AccessVersion.SYSTEM_TENANT_ID;
    }

    private sealed record RoleFact(long Id, long TenantId, string? Name);

    private sealed record UserFact(long Id, long TenantId, bool IsExternal, bool IsPlatformAdmin);
}
