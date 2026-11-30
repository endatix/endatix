using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Integrations;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class WebHookEndpointReconciliationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Startup_waits_for_an_inflight_management_write_then_reconciles_both_owners(bool rotate, bool replace)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        var gate = new AppCommandGate();
        await using var root = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = root.WithWebHostBuilder(b => ConfigureManagementGate(b, gate));
        using var auth = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = auth.DefaultRequestHeaders.Authorization;
        await using var setup = host.Services.CreateAsyncScope();
        var app = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        var (original, next) = await PrepareOwnersAsync(setup.ServiceProvider, world.Tenants.Single().Id, replace);

        await using var runner = host.Services.CreateAsyncScope();
        var db = runner.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        using var pause = gate.PauseInTransactionAt(EndpointUpdate());
        var management = ManageEndpointAsync(client, original, rotate);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        var (pid, scan) = await StartObservedScanAsync(runner.ServiceProvider);
        await WaitForBlockedSessionAsync(app, pid, scan);
        Assert.False(await ImportedAsync(setup.ServiceProvider, next));
        pause.Release();
        var receipt = await management;
        await scan;

        var current = await db.Endpoints.AsNoTracking().SingleAsync(e => e.TenantId == original.TenantId && e.FormId == null, Ct);
        Assert.Equal("""["form_created","form_updated"]""", current.EventTypesJson);
        Assert.True(await ImportedAsync(setup.ServiceProvider, next));
        var secrets = runner.ServiceProvider.GetRequiredService<ISecretProtector>();
        if (replace)
        {
            AssertFresh(original, current, secrets);
            Assert.Null(current.Name);
        }
        else
        {
            AssertRetainedIdentity(original, current, rotate);
        }
        Assert.Equal(!replace, RetainsManagementChange(current, receipt, secrets));
    }

    private static async Task<(int Session, Task Completion)> StartObservedScanAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<IntegrationsDbContext>();
        await db.Database.OpenConnectionAsync(Ct);
        var pid = await SessionAsync(db);
        return (pid, services.GetRequiredService<EndpointBackfill>().RunAsync(Ct));
    }

    private static Task<bool> ImportedAsync(IServiceProvider services, EndpointOwner owner) =>
        services.GetRequiredService<IntegrationsDbContext>().Endpoints.AnyAsync(e =>
            e.TenantId == owner.TenantId && e.FormId == owner.FormId && e.Url == BEFORE && e.Source == "migrated", Ct);

    private static async Task<(WebHookEndpoint Original, EndpointOwner Next)> PrepareOwnersAsync(IServiceProvider services, long tenant, bool replace)
    {
        var app = services.GetRequiredService<AppDbContext>();
        var owner = await SeedOwnerAsync(app, tenant, false);
        Assert.True(await services.GetRequiredService<EndpointOwnerReconciliation>().ReconcileAsync(owner, Ct));
        var original = await services.GetRequiredService<IntegrationsDbContext>().Endpoints.AsNoTracking()
            .SingleAsync(e => e.TenantId == tenant && e.FormId == null, Ct);
        await ChangeMembershipAsync(app, owner, replace);
        return (original, await SeedOwnerAsync(app, tenant, true));
    }

    private static void ConfigureManagementGate(IWebHostBuilder builder, AppCommandGate gate)
    {
        builder.UseSetting("Endatix:FeatureFlags:IntegrationsModule", "true");
        builder.ConfigureTestServices(services =>
        {
            services.ConfigureDbContext<IntegrationsPostgreSqlDbContext>(o => o.AddInterceptors(gate));
            services.ConfigureDbContext<IntegrationsSqlServerDbContext>(o => o.AddInterceptors(gate));
        });
    }

    private static async Task ChangeMembershipAsync(AppDbContext app, EndpointOwner owner, bool replace)
    {
        if (replace)
        {
            await SetOwnerSettingsAsync(app, owner, new WebHookConfiguration());
        }
        var settings = Settings(BEFORE);
        settings.Events["FormUpdated"] = new() { IsEnabled = true, WebHookEndpoints = [new() { Url = BEFORE }] };
        await SetOwnerSettingsAsync(app, owner, settings);
    }

    private static async Task<JsonElement> ManageEndpointAsync(HttpClient client, WebHookEndpoint original, bool rotate)
    {
        var path = $"/api/tenant-settings/webhook-endpoints/{original.Id}";
        using var request = rotate ? new HttpRequestMessage(HttpMethod.Post, path + "/rotate")
            : new HttpRequestMessage(HttpMethod.Put, path)
            {
                Content = JsonContent.Create(new { name = "Renamed", url = BEFORE, events = JsonSerializer.Deserialize<string[]>(original.EventTypesJson) })
            };
        request.Headers.IfMatch.ParseAdd($"\"{original.Version}\"");
        using var response = await client.SendAsync(request, Ct);
        return await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static bool RetainsManagementChange(WebHookEndpoint current, JsonElement receipt, ISecretProtector secrets) =>
        receipt.TryGetProperty("signingSecret", out var issued)
            ? current.SigningSecrets(secrets, DateTimeOffset.UtcNow)[0] == issued.GetString()
            : current.Name == "Renamed";

    private static void AssertRetainedIdentity(WebHookEndpoint original, WebHookEndpoint current, bool rotated)
    {
        Assert.Equal(original.Id, current.Id);
        Assert.Equal(original.LegacyGeneration, current.LegacyGeneration);
        Assert.Equal(original.Version + 2, current.Version);
        if (!rotated)
        {
            Assert.True(original.SigningSecretCiphertext == current.SigningSecretCiphertext);
        }
    }

    [GeneratedRegex(@"UPDATE\s+.*WebHookEndpoints", RegexOptions.IgnoreCase)]
    private static partial Regex EndpointUpdate();
}
