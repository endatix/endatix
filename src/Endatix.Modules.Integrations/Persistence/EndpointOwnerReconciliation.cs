using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class EndpointOwnerReconciliation(IntegrationsDbContext db, EndpointOwnerLock ownerLock, ImportedEndpoints imported)
{
    public async Task<bool> ReconcileAsync(EndpointOwner owner, CancellationToken ct)
    {
        await using var transaction = await ownerLock.BeginAsync(db, owner, ct);
        if (await db.Set<WebHookAuthority>().AnyAsync(ct))
        {
            return true;
        }
        var done = await ImportUnderLockAsync(owner, ct);
        await transaction.CommitAsync(ct);
        return done;
    }

    internal async Task<bool> ImportUnderLockAsync(EndpointOwner owner, CancellationToken ct)
    {
        var settings = await LegacyOwnerSnapshot.ReadAsync(db, owner, ct);
        if (settings is null)
        {
            return false;
        }
        await ImportAsync(owner, settings, ct);
        db.ChangeTracker.Clear();
        return true;
    }

    private async Task ImportAsync(EndpointOwner owner, ImportedDestination[] settings, CancellationToken ct)
    {
        var rows = await db.Endpoints.IgnoreQueryFilters([Endatix.Infrastructure.Data.EndatixQueryFilterNames.Tenant]).AsTracking()
            .Where(e => e.Source == "migrated" && e.TenantId == owner.TenantId && e.FormId == owner.FormId)
            .ToDictionaryAsync(e => e.Url, StringComparer.Ordinal, ct);
        foreach (var entry in settings)
        {
            Upsert(owner, entry, rows);
        }
        foreach (var removed in rows.Values)
        {
            imported.Remove(removed);
        }
        await db.SaveChangesAsync(ct);
    }

    private void Upsert(EndpointOwner owner, ImportedDestination entry, Dictionary<string, WebHookEndpoint> remaining)
    {
        if (remaining.Remove(entry.Settings.Url, out var row))
        {
            if (row.LegacyGeneration == entry.Generation)
            {
                imported.Update(row, entry.Settings);
                return;
            }
            imported.Remove(row);
        }
        db.Endpoints.Add(imported.Create(owner, entry));
    }
}
