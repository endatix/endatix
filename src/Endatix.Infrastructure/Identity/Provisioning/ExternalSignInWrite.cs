using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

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

    /// <summary>The loaded row takes the stored columns, so a later save of it does not write older ones back.</summary>
    private void KeepLoadedRowInStep(AppUser loaded, ExternalSignInColumns columns)
    {
        var entry = identityDbContext.Entry(loaded);
        foreach (var values in new[] { entry.OriginalValues, entry.CurrentValues })
        {
            values[nameof(AppUser.DisplayName)] = columns.DisplayName;
            values[nameof(AppUser.LastLoginAt)] = columns.LastLoginAt;
            values[nameof(AppUser.ExternalRolesJson)] = columns.ExternalRolesJson;
            values[nameof(AppUser.EmailConfirmed)] = true;
        }
    }
}
