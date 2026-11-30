using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Endatix.Modules.Integrations.Delivery;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class SignedWebHookComponentTests
{
    [Fact]
    public async Task ReplaceAsync_ConditionalReplacementOfEnrolledUrl_RequiresNewEnrollmentBeforeAnyPost()
    {
        await using var dedicated = await OwnDatabaseWebHost.StartAsync();
        var world = await dedicated.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var receiver = new StubWebHookReceiver();
        await using var root = new EndatixWebApplicationFactory(dedicated.Database.ConnectionString, dedicated.Database.Provider);
        await using var host = root.WithWebHostBuilder(ConfigureComponents);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var tenant = world.Tenants.Single().Id;
        var seed = await SeedAsync(services, tenant, receiver.UrlFor("original"));
        var trigger = WebHookEvent.Read(seed.Event);
        Assert.True(await services.GetRequiredService<WebHookCutover>().CompleteAsync(new Fence(true), Ct));
        var replacement = receiver.UrlFor("replacement");
        await ReplaceWithConflictsAsync(services, trigger, replacement);
        var delivery = services.GetRequiredService<DeliveryDbContext>();
        await services.GetRequiredService<WebHookPlanner>().Read(seed.Event).RunAsync(Ct);
        var first = await delivery.Deliveries.AsNoTracking().SingleAsync(Ct);
        await ExecuteJobAsync(services, first.CurrentJobId!.Value);
        Assert.Empty(receiver.Received);
        Assert.Empty(await delivery.Attempts.ToListAsync(Ct));
        await using var next = host.Services.CreateAsyncScope();
        await EnrollAndDeliverAsync(next.ServiceProvider, trigger, replacement);
        var call = Assert.Single(receiver.Received);
        Assert.NotNull(call.Headers["X-Endatix-Signature"]);
        Assert.NotNull(call.Headers["webhook-signature"]);
    }

    private static async Task ReplaceWithConflictsAsync(IServiceProvider services, WebHookEvent trigger, string replacement)
    {
        var app = services.GetRequiredService<AppDbContext>();
        var db = services.GetRequiredService<IntegrationsDbContext>();
        var row = await db.Endpoints.AsNoTracking().SingleAsync(e => e.FormId == trigger.FormId, Ct);
        var original = await app.Forms.AsNoTracking().SingleAsync(f => f.Id == trigger.FormId, Ct);
        var request = new LegacyProjectionRequest(new(trigger.TenantId, trigger.FormId), original.WebHookVersion, Settings(replacement))
        { ObservedEndpoints = new Dictionary<long, long> { [row.Id] = row.Version } };
        var writer = services.GetRequiredService<LegacyProjectionChange>();
        Assert.False((await writer.ApplyAsync(request with { ObservedVersion = null }, Ct)).IsSuccess);
        Assert.False((await writer.ApplyAsync(request with { ObservedVersion = Guid.NewGuid() }, Ct)).IsSuccess);
        Assert.False((await writer.ApplyAsync(request with { ObservedEndpoints = new Dictionary<long, long>() }, Ct)).IsSuccess);
        Assert.Equal(row.Id, (await db.Endpoints.AsNoTracking().SingleAsync(e => e.FormId == trigger.FormId, Ct)).Id);
        Assert.True((await writer.ApplyAsync(request, Ct)).IsSuccess);
        Assert.NotEqual(row.Id, (await db.Endpoints.AsNoTracking().SingleAsync(e => e.FormId == trigger.FormId, Ct)).Id);
    }

    private static async Task EnrollAndDeliverAsync(IServiceProvider services, WebHookEvent trigger, string url)
    {
        var app = services.GetRequiredService<AppDbContext>();
        var form = await app.Forms.AsTracking().SingleAsync(f => f.Id == trigger.FormId, Ct);
        Enroll(services, form, url);
        var row = app.OutboxMessages.Add(new OutboxMessage("form.created", $$"""{"formId":"{{form.Id}}"}""",
            trigger.TenantId, DateTime.UtcNow, 1)).Entity;
        await app.SaveChangesAsync(Ct);
        await services.GetRequiredService<WebHookPlanner>().Read(new OutboxMessageView(row)).RunAsync(Ct);
        var delivery = services.GetRequiredService<DeliveryDbContext>();
        var pending = await delivery.Deliveries.AsNoTracking().SingleAsync(d => d.Status == "pending", Ct);
        Assert.IsType<JobOutcome.Succeeded>(await ExecuteJobAsync(services, pending.CurrentJobId!.Value));
    }
}
