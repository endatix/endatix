using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Features.WebHooks;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class NativeOwnerProjection(IntegrationsDbContext db, AppDbContext app)
{
    internal Task<bool> IsActiveAsync(CancellationToken ct) => db.Set<WebHookAuthority>().AnyAsync(ct);

    internal async Task PublishAsync(WebHookEndpoint changed, CancellationToken ct)
    {
        var tx = db.Database.CurrentTransaction ?? throw new InvalidOperationException("An owner transaction is required.");
        app.Database.SetDbConnection(db.Database.GetDbConnection());
        await app.Database.UseTransactionAsync(tx.GetDbTransaction(), ct);
        try
        {
            await WriteAsync(changed, ct);
        }
        finally
        {
            await app.Database.UseTransactionAsync(null, CancellationToken.None);
        }
    }

    private async Task WriteAsync(WebHookEndpoint changed, CancellationToken ct)
    {
        var owner = await OwnerAsync(changed, ct);
        var rows = await db.Endpoints.AsNoTracking().Where(e => e.TenantId == changed.TenantId && e.FormId == changed.FormId).ToListAsync(ct);
        var config = Project(rows);
        LegacyOwnerEdit.SetDocument(owner, config);
        if (changed.LegacyGeneration.HasValue && changed.DeletedAt is null)
        {
            changed.MarkMigrated(owner.WebHookSigning.Require(WebHookDestinations.Key(changed.Url), owner.WebHookVersion).Generation);
        }
        await app.SaveChangesAsync(ct);
        await db.SaveChangesAsync(ct);
    }

    private async Task<IWebHookOwner> OwnerAsync(WebHookEndpoint endpoint, CancellationToken ct) => endpoint.FormId is { } form
        ? await app.Forms.AsTracking().SingleAsync(f => f.TenantId == endpoint.TenantId && f.Id == form, ct)
        : await app.TenantSettings.AsTracking().SingleOrDefaultAsync(t => t.TenantId == endpoint.TenantId, ct)
            ?? app.TenantSettings.Add(new(endpoint.TenantId)).Entity;

    private static WebHookConfiguration Project(List<WebHookEndpoint> endpoints)
    {
        var result = new WebHookConfiguration();
        foreach (var (key, operation) in WebHookOperation.BySettingsKey)
        {
            var matches = endpoints.Where(e => WebHookEndpoint.IncludesEvent(e.EventTypesJson, operation.EventName)).OrderBy(e => e.Id).ToList();
            if (matches.Count != 0)
            {
                result.Events.Add(key, new()
                {
                    IsEnabled = matches.Any(e => e.IsEnabled),
                    WebHookEndpoints = matches.DistinctBy(e => e.Url, StringComparer.Ordinal).Select(e => new WebHookEndpointConfig { Url = e.Url }).ToList()
                });
            }
        }
        return result;
    }
}
