using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Persistence;

// Implemented by the admission owner. A successful check attests an externally held,
// restart-safe fence over producers, workers, settings writers and all outstanding work.
internal interface IWebHookDrainFence
{
    Task<bool> IsFullyDrainedAsync(CancellationToken ct);
}

internal sealed class WebHookCutover(IntegrationsDbContext db, EndpointOwnerLock locks, EndpointOwnerReconciliation reconciliation)
{
    internal Task<bool> UsesRowsAsync(CancellationToken ct) => db.Set<WebHookAuthority>().AnyAsync(ct);

    internal async Task<bool> CompleteAsync(IWebHookDrainFence fence, CancellationToken ct)
    {
        await using var tx = await locks.BeginCutoverAsync(db, ct);
        if (await UsesRowsAsync(ct))
        {
            return true;
        }
        if (!await fence.IsFullyDrainedAsync(ct) || !await ReconcileAllAsync(ct))
        {
            return false;
        }
        db.Add(new WebHookAuthority());
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private async Task<bool> ReconcileAllAsync(CancellationToken ct)
    {
        // The final census cannot inherit an HTTP caller's tenant filter. Use the
        // connection holding the exclusive lock, also for the legacy owner tables.
        const string owners = """
            SELECT "TenantId", CAST(NULL AS bigint) AS "FormId" FROM "TenantSettings" WHERE "WebHookSettingsJson" IS NOT NULL
            UNION SELECT "TenantId", "Id" FROM "Forms" WHERE "WebHookSettingsJson" IS NOT NULL
            UNION SELECT "TenantId", "FormId" FROM integrations."WebHookEndpoints" WHERE "Source" = 'migrated' AND "DeletedAt" IS NULL
            """;
        foreach (var owner in await db.Database.SqlQueryRaw<EndpointOwner>(owners).ToListAsync(ct))
        {
            if (!await reconciliation.ImportUnderLockAsync(owner, ct))
            {
                return false;
            }
        }
        return true;
    }
}
