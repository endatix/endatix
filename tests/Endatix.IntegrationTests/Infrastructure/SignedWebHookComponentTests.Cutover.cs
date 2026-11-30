using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Endatix.Modules.Integrations.Delivery;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class SignedWebHookComponentTests
{
    [Fact]
    public async Task CompleteAsync_RequiresDrainAndReadableOwners_RestartNeverImportsAfterReceipt()
    {
        await using var dedicated = await OwnDatabaseWebHost.StartAsync();
        var world = await dedicated.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var scope = world.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var handoff = services.GetRequiredService<WebHookCutover>();
        var app = services.GetRequiredService<AppDbContext>();
        var db = services.GetRequiredService<IntegrationsDbContext>();
        var form = app.Forms.Add(Form.Create(new(world.Tenants.Single().Id, "Final owner"))).Entity;
        app.Entry(form).Property(f => f.WebHookSettingsJson).CurrentValue = """{"Events":{"FormCreated":false}}""";
        await app.SaveChangesAsync(Ct);
        Assert.False(await handoff.CompleteAsync(new Fence(true), Ct));
        Assert.False(await handoff.UsesRowsAsync(Ct));

        app.Entry(form).Property(f => f.WebHookSettingsJson).CurrentValue = JsonSerializer.Serialize(Settings("https://before.invalid"));
        await app.SaveChangesAsync(Ct);
        Assert.False(await handoff.CompleteAsync(new Fence(false), Ct));
        Assert.All(await Task.WhenAll(CompleteAsync(world.Services), CompleteAsync(world.Services)), Assert.True);
        Assert.True(await handoff.UsesRowsAsync(Ct));
        var before = await db.Endpoints.AsNoTracking().SingleAsync(e => e.FormId == form.Id, Ct);
        form.UpdateWebHookSettings(Settings("https://after.invalid"));
        await app.SaveChangesAsync(Ct);
        await using var restart = world.Services.CreateAsyncScope();
        await restart.ServiceProvider.GetRequiredService<EndpointBackfill>().RunAsync(Ct);
        Assert.Equal(before.Id, (await db.Endpoints.AsNoTracking().SingleAsync(e => e.FormId == form.Id, Ct)).Id);
        await using var incompatible = new EndatixWebApplicationFactory(dedicated.Database.ConnectionString, dedicated.Database.Provider);
        await using var withoutJobs = incompatible.WithWebHostBuilder(builder => builder.UseSetting("Endatix:FeatureFlags:JobsModule", "false"));
        var error = Assert.Throws<InvalidOperationException>(() => withoutJobs.CreateClient());
        Assert.Contains("Legacy delivery cannot start", error.Message, StringComparison.Ordinal);
    }

    private static async Task<bool> CompleteAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<WebHookCutover>().CompleteAsync(new Fence(true), Ct);
    }

    private sealed class Fence(bool drained) : IWebHookDrainFence
    {
        public Task<bool> IsFullyDrainedAsync(CancellationToken ct) => Task.FromResult(drained);
    }

    private static WebHookConfiguration Settings(string url) => new()
    { Events = { ["FormCreated"] = new() { IsEnabled = true, WebHookEndpoints = [new() { Url = url }] } } };

    [Fact]
    public async Task ConvertAsync_TenantBoundEvent_OverrideBeforePrepareSkipsWithoutPost()
    {
        await using var dedicated = await OwnDatabaseWebHost.StartAsync();
        var world = await dedicated.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var root = new EndatixWebApplicationFactory(dedicated.Database.ConnectionString, dedicated.Database.Provider);
        await using var host = root.WithWebHostBuilder(ConfigureComponents);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var tenant = world.Tenants.Single().Id;
        var app = services.GetRequiredService<AppDbContext>();
        const string url = "https://tenant.invalid";
        var settings = await app.TenantSettings.AsTracking().SingleOrDefaultAsync(t => t.TenantId == tenant, Ct)
            ?? app.TenantSettings.Add(new(tenant)).Entity;
        settings.UpdateWebHookSettings(Settings(url));
        var form = app.Forms.Add(Form.Create(new(tenant, "Inherits settings"))).Entity;
        await app.SaveChangesAsync(Ct);
        var row = new OutboxMessage("form.created", JsonSerializer.Serialize(new { formId = form.Id }), tenant, DateTime.UtcNow, 1);
        app.OutboxMessages.Add(row);
        await app.SaveChangesAsync(Ct);
        await services.GetRequiredService<EndpointBackfill>().RunAsync(Ct);
        var key = WebHookDestinations.Key(url);
        var original = new WebHookDeliveryPayload(row.Id, key)
        { OwnerFormId = null, Generation = settings.WebHookSigning.Require(key, settings.WebHookVersion).Generation };
        var converter = services.GetRequiredService<WebHookConversion>();
        Assert.IsType<JobOutcome.Failed>(await converter.ConvertAsync(tenant, new(row.Id, key), Ct));
        Assert.IsType<JobOutcome.Succeeded>(await converter.ConvertAsync(tenant, original, Ct));
        Assert.IsType<JobOutcome.Succeeded>(await converter.ConvertAsync(tenant, original, Ct));
        var delivery = services.GetRequiredService<DeliveryDbContext>();
        var planned = await delivery.Deliveries.AsNoTracking().SingleAsync(Ct);
        var binding = new RunBinding(planned.Identity, planned.CurrentJobId!.Value) { JobType = WebHookDeliveryServices.JOB };
        form.UpdateWebHookSettings(Settings(url));
        await app.SaveChangesAsync(Ct);
        Assert.IsType<JobOutcome.Failed>(await converter.ConvertAsync(tenant, original, Ct));
        var worker = services.GetRequiredService<IDeliveryWorkerPort>();
        var claim = Assert.IsType<DeliveryClaim>(await worker.ClaimAsync(binding, Ct));
        Assert.IsType<Preparation.Skip>(await worker.PrepareAsync(claim, Ct));
        Assert.Empty(await delivery.Attempts.ToListAsync(Ct));
        Assert.Single(await services.GetRequiredService<IntegrationsDbContext>().Set<ConvertedWebHookBinding>().ToListAsync(Ct));
    }
}
