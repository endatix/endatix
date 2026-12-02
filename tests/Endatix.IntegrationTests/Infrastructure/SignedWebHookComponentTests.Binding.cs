using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Endatix.Modules.Integrations.Delivery;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Endatix.IntegrationTests;

public sealed partial class SignedWebHookComponentTests
{
    [Fact]
    public async Task ConvertAsync_CrashBeforePlanning_RetriesOriginalBindingAndResendChecksItsIncarnation()
    {
        await using var dedicated = await OwnDatabaseWebHost.StartAsync();
        var world = await dedicated.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var receiver = new StubWebHookReceiver();
        await using var root = new EndatixWebApplicationFactory(dedicated.Database.ConnectionString, dedicated.Database.Provider);
        await using var host = root.WithWebHostBuilder(ConfigureComponents);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var tenant = world.Tenants.Single().Id;
        var url = receiver.UrlFor("original");
        var seed = await SeedAsync(services, tenant, url);
        var db = services.GetRequiredService<IntegrationsDbContext>();
        var endpoint = await db.Endpoints.AsTracking().SingleAsync(Ct);
        var original = new WebHookDeliveryPayload(seed.Event.Id, WebHookDestinations.Key(url))
        { OwnerFormId = endpoint.FormId, Generation = endpoint.LegacyGeneration };
        await FailBeforePlanningAsync(services, tenant, original);
        Assert.Single(await db.Set<ConvertedWebHookBinding>().AsNoTracking().ToListAsync(Ct));
        var converter = services.GetRequiredService<WebHookConversion>();
        Assert.IsType<JobOutcome.Succeeded>(await converter.ConvertAsync(tenant, original, Ct));
        Assert.IsType<JobOutcome.Succeeded>(await converter.ConvertAsync(tenant, original, Ct));
        var deliveries = services.GetRequiredService<DeliveryDbContext>();
        var first = await deliveries.Deliveries.AsNoTracking().SingleAsync(Ct);
        Assert.IsType<JobOutcome.Succeeded>(await ExecuteJobAsync(services, first.CurrentJobId!.Value));
        var resent = await services.GetRequiredService<IDeliveryPlanner>().ResendAsync(first.Identity, 55, Ct);
        Assert.True(resent.IsSuccess);
        endpoint.SetUrl(receiver.UrlFor("replacement"));
        await db.SaveChangesAsync(Ct);
        endpoint.SetUrl(url);
        await db.SaveChangesAsync(Ct);
        var current = await deliveries.Deliveries.AsNoTracking().SingleAsync(Ct);
        Assert.IsType<JobOutcome.Succeeded>(await ExecuteJobAsync(services, current.CurrentJobId!.Value));
        Assert.Equal("skipped", (await deliveries.Deliveries.AsNoTracking().SingleAsync(Ct)).Status);
        Assert.Single(receiver.Received);
    }

    private static async Task FailBeforePlanningAsync(IServiceProvider services, long tenant, WebHookDeliveryPayload payload)
    {
        var planner = Substitute.For<IDeliveryPlanner>();
        planner.PlanAsync(Arg.Any<DeliveryDestination>(), Arg.Any<MessageInput>(), Ct)
            .Returns(Task.FromException<DeliveryRun>(new IOException("Planning interrupted.")));
        var converter = ActivatorUtilities.CreateInstance<WebHookConversion>(services, planner);
        await Assert.ThrowsAsync<IOException>(() => converter.ConvertAsync(tenant, payload, Ct));
        Assert.Empty(await services.GetRequiredService<DeliveryDbContext>().Deliveries.ToListAsync(Ct));
    }
}
