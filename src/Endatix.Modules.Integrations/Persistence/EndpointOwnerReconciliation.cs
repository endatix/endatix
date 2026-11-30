using System.Globalization;
using Endatix.Infrastructure.Data.Locking;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class EndpointOwnerReconciliation(IntegrationsDbContext db, ITransactionLock locks, ImportedEndpoints imported)
{
    public async Task<bool> ReconcileAsync(EndpointOwner owner, CancellationToken ct)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{owner.TenantId}:{owner.FormId}");
        var request = new TransactionLockRequest(TransactionLockScopes.WEBHOOK_ENDPOINT_BACKFILL, key) { Timeout = TimeSpan.FromSeconds(15) };
        await using var transaction = await locks.BeginLockedTransactionAsync(db.Database, request, ct);
        var settings = await LegacyOwnerSnapshot.ReadAsync(db, owner, ct);
        if (settings is null)
        {
            return false;
        }
        await ImportAsync(owner, settings, ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return true;
    }

    private async Task ImportAsync(EndpointOwner owner, ImportedDestination[] settings, CancellationToken ct)
    {
        var rows = await db.Endpoints.AsTracking()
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
