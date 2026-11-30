using Endatix.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Endatix.Infrastructure.Data;

internal static class StaleFormRevision
{
    internal static async Task<long?> FindAsync(DbUpdateConcurrencyException failure, CancellationToken ct)
    {
        if (failure.Entries.Count == 0 || failure.Entries.Any(e => e.Entity is not Form || e.State != EntityState.Modified))
        {
            return null;
        }
        foreach (var entry in failure.Entries)
        {
            var stored = await entry.GetDatabaseValuesAsync(ct);
            if (stored is null || !IsLiveWinner((Form)entry.Entity, entry, stored))
            {
                return null;
            }
        }
        return ((Form)failure.Entries[0].Entity).Id;
    }

    private static bool IsLiveWinner(Form form, EntityEntry entry, PropertyValues stored) =>
        stored.GetValue<long>(nameof(Form.TenantId)) == form.TenantId &&
        !stored.GetValue<bool>(nameof(Form.IsDeleted)) &&
        stored.GetValue<long>(nameof(Form.Revision)) > entry.OriginalValues.GetValue<long>(nameof(Form.Revision)) &&
        entry.Metadata.GetProperties().Where(p => p.IsConcurrencyToken && p.Name != nameof(Form.Revision))
            .All(p => Equals(stored[p], entry.OriginalValues[p]));
}
