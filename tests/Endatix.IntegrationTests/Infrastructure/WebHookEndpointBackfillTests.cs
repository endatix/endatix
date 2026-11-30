using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Integrations;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
public sealed class WebHookEndpointBackfillTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string HEADER = "X-Fixture-Key";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reconciliation_tracks_legacy_changes_and_cleared_or_removed_owners()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var scope = world.Services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var migration = scope.ServiceProvider.GetRequiredService<EndpointBackfill>();
        var id = world.Tenants.Single().Id;
        const string url = "https://receiver.invalid/imported";
        var form = Form.Create(new(id, "Owner", WebHookSettingsJson: Document(url, true)));
        app.Forms.Add(form);
        var tenant = await app.TenantSettings.SingleOrDefaultAsync(s => s.TenantId == id, Ct) ?? app.TenantSettings.Add(new(id)).Entity;
        tenant.UpdateWebHookSettings(JsonSerializer.Deserialize<WebHookConfiguration>(Document(url, true))!);
        await app.SaveChangesAsync(Ct);
        var native = new Modules.Integrations.WebHookEndpoint(id, form.Id, url);
        db.Endpoints.Add(native);
        await db.SaveChangesAsync(Ct);
        await migration.RunAsync(Ct);
        var imported = db.Endpoints.AsNoTracking().Where(e => e.TenantId == id && e.Source == "migrated" && e.Url == url);
        var original = await imported.SingleAsync(e => e.FormId == form.Id, Ct);
        await ChangeLegacyAsync(form, scope.ServiceProvider, original);

        form.UpdateWebHookSettings(null);
        app.TenantSettings.Remove(tenant);
        await app.SaveChangesAsync(Ct);
        await RestartAsync();
        Assert.False(await imported.AnyAsync(Ct));
        Assert.True(await db.Endpoints.AnyAsync(e => e.Id == native.Id, Ct));
        var archived = await db.Endpoints.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete])
            .AsNoTracking().SingleAsync(e => e.Id == original.Id, Ct);
        Assert.NotNull(archived.DeletedAt);
        form.UpdateWebHookSettings(JsonSerializer.Deserialize<WebHookConfiguration>(Document(url, false)));
        await app.SaveChangesAsync(Ct);
        await migration.RunAsync(Ct);
        var added = await imported.SingleAsync(Ct);
        Assert.NotEqual(original.Id, added.Id);
        Assert.False(original.SigningSecretCiphertext == added.SigningSecretCiphertext);
    }

    private async Task RestartAsync()
    {
        await using var restarted = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        using var client = restarted.CreateClient();
        using var response = await client.GetAsync(new Uri("/health", UriKind.Relative), Ct);
        response.EnsureSuccessStatusCode();
    }

    private static async Task ChangeLegacyAsync(Form form, IServiceProvider services, Modules.Integrations.WebHookEndpoint original)
    {
        var settings = JsonSerializer.Deserialize<WebHookConfiguration>(Document(original.Url, false))!;
        settings.Events.Remove("FormDeleted");
        foreach (var config in settings.Events.Values)
        {
            config.IsEnabled = false;
        }

        form.UpdateWebHookSettings(settings);
        await services.GetRequiredService<AppDbContext>().SaveChangesAsync(Ct);
        var migration = services.GetRequiredService<EndpointBackfill>();
        await Task.WhenAll(RunInOwnScopeAsync(services), RunInOwnScopeAsync(services));
        var rows = services.GetRequiredService<IntegrationsDbContext>().Endpoints.AsNoTracking();
        var updated = await rows.SingleAsync(e => e.Id == original.Id, Ct);
        Assert.False(updated.IsEnabled);
        Assert.Equal(original.Version + 1, updated.Version);
        Assert.Equal("""["form_created","form_updated"]""", updated.EventTypesJson);
        Assert.True(original.SigningSecretCiphertext == updated.SigningSecretCiphertext);
        var headers = services.GetRequiredService<EndpointHeaders>();
        Assert.Empty(headers.ForEvent(updated.TenantId, updated.CustomHeadersCiphertext, "form_created"));
        await migration.RunAsync(Ct);
        var repeated = await rows.SingleAsync(e => e.Id == original.Id, Ct);
        Assert.Equal(updated.Version, repeated.Version);
        Assert.True(updated.CustomHeadersCiphertext == repeated.CustomHeadersCiphertext);
    }

    private static async Task RunInOwnScopeAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<EndpointBackfill>().RunAsync(Ct);
    }

    [Fact]
    public async Task Repeated_backfill_keeps_one_row_per_owner_and_the_first_credential_per_event()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        var tenantId = world.Tenants.Single().Id;
        await using var scope = world.Services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var url = "https://example.org/" + new string('z', 4100);
        var form = Form.Create(new(tenantId, "Import fixture", WebHookSettingsJson: Document(url, false)));
        app.Forms.Add(form);
        var tenant = await app.TenantSettings.SingleOrDefaultAsync(s => s.TenantId == tenantId, Ct);
        if (tenant is null)
        {
            app.TenantSettings.Add(new(tenantId, webHookSettingsJson: Document(url, true)));
        }
        else
        {
            app.Entry(tenant).Property(s => s.WebHookSettingsJson).CurrentValue = Document(url, true);
        }

        await app.SaveChangesAsync(Ct);
        var migration = scope.ServiceProvider.GetRequiredService<EndpointBackfill>();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var rows = db.Endpoints.AsNoTracking().Where(e => e.TenantId == tenantId && e.Url == url).OrderBy(e => e.Id);

        await migration.RunAsync(Ct);
        var first = await rows.ToListAsync(Ct);
        await migration.RunAsync(Ct);
        var second = await rows.ToListAsync(Ct);

        Assert.Equal(2, first.Count);
        Assert.Equal(first.Select(e => (e.Id, e.SigningSecretCiphertext, e.CustomHeadersCiphertext)),
            second.Select(e => (e.Id, e.SigningSecretCiphertext, e.CustomHeadersCiphertext)));
        var headers = scope.ServiceProvider.GetRequiredService<EndpointHeaders>();
        AssertEventSettings(second.Single(e => e.FormId is null), headers, "first");
        AssertEventSettings(second.Single(e => e.FormId == form.Id), headers, null);
    }

    private static void AssertEventSettings(Modules.Integrations.WebHookEndpoint endpoint, EndpointHeaders headers, string? first)
    {
        Assert.Null(endpoint.UrlDigest);
        Assert.Equal("migrated", endpoint.Source);
        var ciphertext = endpoint.CustomHeadersCiphertext;
        Assert.Equal(first, headers.ForEvent(endpoint.TenantId, ciphertext, "form_created").GetValueOrDefault(HEADER));
        Assert.Equal("second", headers.ForEvent(endpoint.TenantId, ciphertext, "form_updated")[HEADER]);
        Assert.Empty(headers.ForEvent(endpoint.TenantId, ciphertext, "form_deleted"));
    }

    private static string Document(string url, bool authenticatedFirst)
    {
        var settings = new WebHookConfiguration();
        WebHookEndpointConfig Entry(string? key) => new()
        {
            Url = url,
            Authentication = key is null ? null : new() { Type = "ApiKey", ApiKeyHeader = HEADER, ApiKey = key }
        };
        settings.Events["FormCreated"] = new()
        {
            IsEnabled = true,
            WebHookEndpoints = authenticatedFirst
            ? [Entry("first"), Entry(null)] : [Entry(null), Entry("first")]
        };
        settings.Events["FormUpdated"] = new() { IsEnabled = true, WebHookEndpoints = [Entry("second")] };
        settings.Events["FormDeleted"] = new() { IsEnabled = true, WebHookEndpoints = [Entry(null)] };
        return JsonSerializer.Serialize(settings);
    }
}
