using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Delivery.Persistence;
using Endatix.Modules.Integrations.Delivery;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class SignedWebHookComponentTests
{
    [Fact]
    public async Task PlanAsync_SameUrlOnBothOwners_DeliversOneMessageTwiceAndMasksReservedCredential()
    {
        await using var dedicated = await OwnDatabaseWebHost.StartAsync();
        var world = await dedicated.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var receiver = new StubWebHookReceiver();
        await using var root = new EndatixWebApplicationFactory(dedicated.Database.ConnectionString, dedicated.Database.Provider);
        await using var host = root.WithWebHostBuilder(ConfigureComponents);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var tenant = world.Tenants.Single().Id;
        var url = receiver.UrlFor("shared");
        var form = await SeedAsync(services, tenant, url);
        await AddTenantCollisionAsync(services, tenant, url);
        var plan = services.GetRequiredService<WebHookPlanner>().Read(form.Event);
        await plan.RunAsync(Ct);
        await plan.RunAsync(Ct);
        var db = services.GetRequiredService<DeliveryDbContext>();
        Assert.Single(await db.Messages.ToListAsync(Ct));
        var jobs = await db.Deliveries.Select(d => d.CurrentJobId!.Value).ToListAsync(Ct);
        Assert.Equal(2, jobs.Count);
        foreach (var id in jobs)
        {
            await ExecuteJobAsync(services, id);
        }
        Assert.Equal(2, receiver.Received.Count);
        VerifyReceipt(receiver.Received.Single(c => c.Headers["webhook-signature"] is not null), form);
        var tenantCall = receiver.Received.Single(c => c.Headers["webhook-id"] == "synthetic-credential");
        Assert.Null(tenantCall.Headers["webhook-timestamp"]);
        Assert.Equal(receiver.Received.First().Body, receiver.Received.Last().Body);
        Assert.DoesNotContain(await db.Attempts.Select(a => a.RequestHeadersJson).ToListAsync(Ct),
            h => h?.Contains("synthetic-credential", StringComparison.Ordinal) == true);
    }

    private static async Task AddTenantCollisionAsync(IServiceProvider services, long tenant, string url)
    {
        var app = services.GetRequiredService<AppDbContext>();
        var settings = Settings(url);
        settings.Events["FormCreated"].WebHookEndpoints[0].Authentication = new()
        { Type = "ApiKey", ApiKeyHeader = "WebHook-ID", ApiKey = "synthetic-credential" };
        var owner = await app.TenantSettings.AsTracking().SingleOrDefaultAsync(t => t.TenantId == tenant, Ct)
            ?? app.TenantSettings.Add(new(tenant)).Entity;
        owner.UpdateWebHookSettings(settings);
        await app.SaveChangesAsync(Ct);
        await services.GetRequiredService<EndpointBackfill>().RunAsync(Ct);
    }
}
