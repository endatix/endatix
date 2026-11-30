using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.Modules.Delivery;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class DeliveryModuleTests
{
    [Fact]
    public async Task PlanAsync_AfterCommitBeforeEnqueue_ConcurrentReplaysCreateOneJobPerTenant()
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var node = await StartAsync(jobs, store, new());
        using var scope = node.Services.CreateScope();
        var services = scope.ServiceProvider;
        var planning = services.GetRequiredService<DeliveryPlanning>();
        var saved = await planning.SaveAsync(_destination, Message("first snapshot"), Ct);
        Assert.Null(saved.CurrentJobId);

        var replays = await Task.WhenAll(PlanInScopeAsync(services, _destination), PlanInScopeAsync(services, _destination));
        Assert.All(replays, run => Assert.Equal(saved.Identity, run));
        var other = _destination with { Producer = _destination.Producer with { TenantId = 322 } };
        await PlanInScopeAsync(services, other);
        var db = services.GetRequiredService<DeliveryDbContext>();
        var original = await db.Messages.AsNoTracking().SingleAsync(m => m.TenantId == 321, Ct);
        Assert.Equal("first snapshot", original.Content);
        Assert.Equal(2, await db.Messages.CountAsync(Ct));
        Assert.Equal(2, await db.Deliveries.CountAsync(d => d.CurrentJobId != null, Ct));
        Assert.Equal(2, await jobs.CountAsync("""SELECT count(*) FROM jobs."BackgroundJobs" """, Ct));
    }

    private static async Task<DeliveryRun> PlanInScopeAsync(IServiceProvider services, DeliveryDestination destination)
    {
        using var scope = services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IDeliveryPlanner>().PlanAsync(destination, Message("replay"), Ct);
    }
}
