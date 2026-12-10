using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Endatix.Infrastructure.Identity.Provisioning;

/// <summary>The columns an external sign-in writes on a stored user, besides <c>EmailConfirmed</c>.</summary>
internal readonly record struct ExternalSignInColumns(string? DisplayName, DateTimeOffset LastLoginAt, string ExternalRolesJson);

/// <summary>
/// Writes an external sign-in's columns in one statement. <see cref="UserManager{TUser}.UpdateAsync"/> rotates
/// <c>ConcurrencyStamp</c> on every save, so each parallel request that loaded the row before it would be refused.
/// </summary>
internal sealed class ExternalSignInWrite(AppIdentityDbContext identityDbContext)
{
    /// <summary>
    /// Writes the columns unless the row moved tenant or an administrator locked it since it was loaded.
    /// Returns whether the row was written.
    /// </summary>
    public async Task<bool> TryWriteAsync(AppUser loaded, ExternalSignInColumns columns, CancellationToken cancellationToken)
    {
        var rows = await identityDbContext.Users.IgnoreQueryFilters()
            .Where(stored => stored.Id == loaded.Id && stored.TenantId == loaded.TenantId)
            .Where(AccountLock.NotDeactivated)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(stored => stored.DisplayName, columns.DisplayName)
                .SetProperty(stored => stored.LastLoginAt, columns.LastLoginAt)
                .SetProperty(stored => stored.ExternalRolesJson, columns.ExternalRolesJson)
                .SetProperty(stored => stored.EmailConfirmed, true),
                cancellationToken);

        if (rows != 1)
        {
            return false;
        }

        KeepLoadedRowInStep(loaded, columns);
        return true;
    }

    /// <summary>
    /// The loaded row takes the stored columns as both its current and original values, and they are not marked
    /// modified, so a later save of the row neither writes older values back nor writes these again. A row the context
    /// no longer tracks is left alone.
    /// </summary>
    internal void KeepLoadedRowInStep(AppUser loaded, ExternalSignInColumns columns)
    {
        var entry = identityDbContext.Entry(loaded);
        if (entry.State == EntityState.Detached)
        {
            return;
        }

        Store(entry.Property(user => user.DisplayName), columns.DisplayName);
        Store(entry.Property(user => user.LastLoginAt), columns.LastLoginAt);
        Store(entry.Property(user => user.ExternalRolesJson), columns.ExternalRolesJson);
        Store(entry.Property(user => user.EmailConfirmed), true);
    }

    private static void Store<TValue>(PropertyEntry<AppUser, TValue> property, TValue value)
    {
        property.CurrentValue = value;
        property.OriginalValue = value;
        property.IsModified = false;
    }
}
