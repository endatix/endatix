using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Integrations.Persistence;

// Implemented by the admission owner. A successful check attests an externally held,
// restart-safe fence over producers, workers, settings writers and all outstanding work.
internal interface IWebHookDrainFence
{
    Task<bool> IsFullyDrainedAsync(CancellationToken ct);
}

internal sealed class WebHookCutover(IntegrationsDbContext db, EndpointOwnerLock locks, FinalWebHookSettings settings)
    : Endatix.Core.Features.WebHooks.IWebHookRowAuthority
{
    public Task<bool> UsesRowsAsync(CancellationToken ct) => db.Set<WebHookAuthority>().AnyAsync(ct);

    internal async Task<bool> CompleteAsync(IWebHookDrainFence fence, CancellationToken ct)
    {
        await using var tx = await locks.BeginCutoverAsync(db, ct);
        if (await UsesRowsAsync(ct))
        {
            return true;
        }
        if (!await fence.IsFullyDrainedAsync(ct) || !await settings.ReconcileAllAsync(ct))
        {
            return false;
        }
        db.Add(new WebHookAuthority());
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

}

internal sealed class FinalWebHookSettings(IntegrationsDbContext db, EndpointOwnerReconciliation reconciliation, NativeOwnerProjection projection)
{
    internal async Task<bool> ReconcileAllAsync(CancellationToken ct)
    {
        foreach (var owner in await OwnersAsync(ct))
        {
            if (!await reconciliation.ImportUnderLockAsync(owner, ct))
            {
                return false;
            }
            var native = await db.Endpoints.AsNoTracking().FirstOrDefaultAsync(e => e.TenantId == owner.TenantId
                && e.FormId == owner.FormId && e.Source != "migrated", ct);
            if (native is not null)
            { await projection.PublishAsync(native, ct); }
        }
        return true;
    }

    private Task<List<EndpointOwner>> OwnersAsync(CancellationToken ct)
    {
        // The final census cannot inherit an HTTP caller's tenant filter. Use the
        // connection holding the exclusive lock, also for the legacy owner tables.
        const string owners = """
            SELECT "TenantId", CAST(NULL AS bigint) AS "FormId" FROM "TenantSettings" WHERE "WebHookSettingsJson" IS NOT NULL
            UNION SELECT "TenantId", "Id" FROM "Forms" WHERE "WebHookSettingsJson" IS NOT NULL
            UNION SELECT "TenantId", "FormId" FROM integrations."WebHookEndpoints" WHERE "DeletedAt" IS NULL
            """;
        return db.Database.SqlQueryRaw<EndpointOwner>(owners).ToListAsync(ct);
    }
}
