using System.Globalization;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Framework.Modules;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class EndpointBackfillContributor : IDbContextMigrationContributor
{
    public Task MigrateAsync(IServiceProvider scopedProvider, ILogger logger, CancellationToken cancellationToken = default) =>
        scopedProvider.GetRequiredService<EndpointBackfill>().RunAsync(cancellationToken);
}

internal sealed class EndpointBackfill(AppDbContext app, IntegrationsDbContext db, ITransactionLock locks,
    ISecretProtector secrets, TimeProvider clock)
{
    private readonly EndpointHeaders _headers = new(secrets);

    internal async Task RunAsync(CancellationToken ct)
    {
        var tenants = app.TenantSettings.AsNoTracking().Where(s => s.WebHookSettingsJson != null)
            .Select(s => new Owner(s.TenantId, null));
        var forms = app.Forms.AsNoTracking().Where(f => f.WebHookSettingsJson != null)
            .Select(f => new Owner(f.TenantId, f.Id));
        var existing = db.Endpoints.AsNoTracking().Where(e => e.Source == "migrated")
            .Select(e => new Owner(e.TenantId, e.FormId)).Distinct();
        var owners = new HashSet<Owner>();
        foreach (var query in new[] { tenants, forms, existing })
        {
            owners.UnionWith(await query.ToListAsync(ct));
        }
        foreach (var owner in owners)
        {
            await MigrateOwnerAsync(owner, ct);
        }
    }

    private async Task MigrateOwnerAsync(Owner owner, CancellationToken ct)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"{owner.TenantId}:{owner.FormId}");
        var request = new TransactionLockRequest(TransactionLockScopes.WEBHOOK_ENDPOINT_BACKFILL, key) { Timeout = TimeSpan.FromSeconds(15) };
        await using var transaction = await locks.BeginLockedTransactionAsync(db.Database, request, ct);
        var document = await ReadAsync(owner, ct);
        var settings = string.IsNullOrEmpty(document) ? new WebHookConfiguration()
            : JsonSerializer.Deserialize<WebHookConfiguration>(document) ?? throw new InvalidDataException("Invalid webhook settings.");
        await ImportAsync(owner, settings, ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    private Task<string?> ReadAsync(Owner owner, CancellationToken ct) => owner.FormId.HasValue
        ? app.Forms.Where(f => f.Id == owner.FormId && f.TenantId == owner.TenantId)
            .Select(f => f.WebHookSettingsJson).SingleOrDefaultAsync(ct)
        : app.TenantSettings.Where(s => s.TenantId == owner.TenantId)
            .Select(s => s.WebHookSettingsJson).SingleOrDefaultAsync(ct);

    private async Task ImportAsync(Owner owner, WebHookConfiguration settings, CancellationToken ct)
    {
        var rows = await db.Endpoints.AsTracking()
            .Where(e => e.Source == "migrated" && e.TenantId == owner.TenantId && e.FormId == owner.FormId)
            .ToDictionaryAsync(e => e.Url, StringComparer.Ordinal, ct);
        foreach (var entry in LegacyEndpointSettings.Read(settings))
        {
            Upsert(owner, entry, rows);
        }
        foreach (var removed in rows.Values)
        {
            var now = clock.GetUtcNow();
            removed.Delete(now);
            removed.Modified(now);
        }
        await db.SaveChangesAsync(ct);
    }

    private void Upsert(Owner owner, LegacyEndpointSettings entry, Dictionary<string, WebHookEndpoint> remaining)
    {
        if (remaining.Remove(entry.Url, out var row))
        {
            Update(row, entry);
            return;
        }
        db.Endpoints.Add(Create(owner, entry));
    }

    private void Update(WebHookEndpoint row, LegacyEndpointSettings entry)
    {
        var headersMatch = _headers.Matches(row.TenantId, row.CustomHeadersCiphertext, entry.Headers);
        if (headersMatch && row.IsEnabled == entry.IsEnabled && row.EventTypesJson == JsonSerializer.Serialize(entry.Events))
        {
            return;
        }

        var encrypted = headersMatch ? row.CustomHeadersCiphertext : _headers.Protect(row.TenantId, entry.Headers);
        var now = clock.GetUtcNow();
        row.Configure(row.Name, entry.Events, encrypted);
        SetEnabled(row, entry.IsEnabled, now);
        row.Modified(now);
    }

    private static void SetEnabled(WebHookEndpoint row, bool enabled, DateTimeOffset now)
    {
        if (row.IsEnabled == enabled)
        {
            return;
        }
        if (enabled)
        {
            row.Enable();
        }
        else
        {
            row.Disable(now, "manual");
        }
    }
    private WebHookEndpoint Create(Owner owner, LegacyEndpointSettings entry)
    {
        var endpoint = new WebHookEndpoint(owner.TenantId, owner.FormId, entry.Url);
        var now = clock.GetUtcNow();
        endpoint.Initialize(null, now);
        endpoint.MarkMigrated();
        endpoint.Configure(null, entry.Events, _headers.Protect(owner.TenantId, entry.Headers));
        endpoint.IssueSecret(secrets, now);
        if (!entry.IsEnabled)
        {
            endpoint.Disable(now, "manual");
        }
        return endpoint;
    }

    private sealed record Owner(long TenantId, long? FormId);
}
