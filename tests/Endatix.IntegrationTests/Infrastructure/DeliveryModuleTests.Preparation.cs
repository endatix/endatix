using Endatix.Core.Abstractions.BackgroundJobs;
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
    public async Task ExecuteAsync_DeferBlockAndUnblock_OpenNoAttemptBeforeReady()
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        var until = DateTimeOffset.UtcNow.AddHours(1);
        var probe = new Probe { Preparation = new Preparation.Defer(until) };
        await using var node = await StartAsync(jobs, store, probe);
        using var scope = node.Services.CreateScope();
        var services = scope.ServiceProvider;
        var planner = services.GetRequiredService<IDeliveryPlanner>();
        var db = services.GetRequiredService<DeliveryDbContext>();
        await planner.PlanAsync(_destination, Message(""), Ct);
        Assert.Equal(new JobOutcome.Defer(until), await ExecuteAsync(services));
        probe.Preparation = new Preparation.Block("inactive");
        Assert.Equal(JobOutcome.Success, await ExecuteAsync(services));
        await planner.CancelAsync(_destination.Producer with { TenantId = 123 }, Ct);
        Assert.Equal("blocked", (await db.Deliveries.AsNoTracking().SingleAsync(Ct)).Status);
        await planner.UnblockAsync(_destination.Producer, Ct);
        var advanced = await db.Deliveries.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(2, advanced.Run);
        Assert.Equal("pending", advanced.Status);
        await ExecuteAsync(services);
        await planner.CancelAsync(_destination.Producer, Ct);
        Assert.Equal("canceled", (await db.Deliveries.AsNoTracking().SingleAsync(Ct)).Status);
        Assert.Empty(await db.Attempts.ToListAsync(Ct));
        Assert.Empty(probe.Bodies);
    }

    [Fact]
    public async Task ExecuteAsync_DeterministicFailure_PreservesSafeReasonAndBoundsDiagnostics()
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        var probe = new Probe
        {
            Outcome = new SendOutcome.Failed("refused", "The target refused the request.")
            {
                HttpStatus = 400,
                ResponseHeaders = new Dictionary<string, string> { ["Custom"] = "not-for-history" },
                SafeResponseBody = new string('é', 1025)
            }
        };
        await using var node = await StartAsync(jobs, store, probe);
        using var scope = node.Services.CreateScope();
        var services = scope.ServiceProvider;
        await services.GetRequiredService<IDeliveryPlanner>().PlanAsync(_destination, Message(""), Ct);
        Assert.Equal(new JobOutcome.Failed("The target refused the request."), await ExecuteAsync(services));
        var db = services.GetRequiredService<DeliveryDbContext>();
        var attempt = await db.Attempts.AsNoTracking().SingleAsync(Ct);
        Assert.Equal("failed", attempt.Outcome);
        Assert.Equal(400, attempt.HttpStatus);
        Assert.Equal(new string('é', 1024), attempt.ResponseBody);
        Assert.DoesNotContain("not-for-history", attempt.ResponseHeadersJson);
        Assert.Equal("failed", (await db.Deliveries.AsNoTracking().SingleAsync(Ct)).Status);
    }

    private static async Task<JobOutcome> ExecuteAsync(IServiceProvider services)
    {
        var row = await services.GetRequiredService<DeliveryDbContext>().Deliveries.AsNoTracking().SingleAsync(Ct);
        var handler = services.GetRequiredKeyedService<IBackgroundJobHandler>(RunPayload.JobType);
        return await handler.ExecuteAsync(Job(new(row.Identity, row.CurrentJobId!.Value)), Ct);
    }
}
