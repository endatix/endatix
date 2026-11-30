using Endatix.Framework.Modules;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class EndpointBackfillContributor : IDbContextMigrationContributor
{
    public Task MigrateAsync(IServiceProvider scopedProvider, ILogger logger, CancellationToken cancellationToken = default) =>
        scopedProvider.GetRequiredService<EndpointBackfill>().RunAsync(cancellationToken);
}

internal sealed partial class EndpointBackfill(EndpointOwnerScan scan, EndpointOwnerReconciliation reconciliation, ILogger<EndpointBackfill> logger)
{
    internal async Task RunAsync(CancellationToken ct)
    {
        if (await scan.UsesRowsAsync(ct))
        {
            return;
        }
        foreach (var owner in await scan.ReadAsync(ct))
        {
            if (!await reconciliation.ReconcileAsync(owner, ct))
            {
                LogInvalidSettings(logger, owner.TenantId, owner.FormId);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook settings for tenant {TenantId}, form {FormId} could not be imported. Correct this owner's webhook settings and rerun migration. Existing destinations were retained.")]
    private static partial void LogInvalidSettings(ILogger logger, long tenantId, long? formId);
}

internal sealed class EndpointOwnerScan(AppDbContext app, IntegrationsDbContext db)
{
    internal Task<bool> UsesRowsAsync(CancellationToken ct) => db.Set<WebHookAuthority>().AnyAsync(ct);

    internal async Task<HashSet<EndpointOwner>> ReadAsync(CancellationToken ct)
    {
        var tenants = app.TenantSettings.AsNoTracking().Where(s => s.WebHookSettingsJson != null)
            .Select(s => new EndpointOwner(s.TenantId, null));
        var forms = app.Forms.AsNoTracking().Where(f => f.WebHookSettingsJson != null)
            .Select(f => new EndpointOwner(f.TenantId, f.Id));
        var existing = db.Endpoints.AsNoTracking().Where(e => e.Source == "migrated")
            .Select(e => new EndpointOwner(e.TenantId, e.FormId)).Distinct();
        var owners = new HashSet<EndpointOwner>();
        foreach (var query in new[] { tenants, forms, existing })
        {
            owners.UnionWith(await query.ToListAsync(ct));
        }
        return owners;
    }
}

internal sealed record EndpointOwner(long TenantId, long? FormId);
