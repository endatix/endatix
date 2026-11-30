using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class DeliveryModuleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileAsync_PreparationExhausted_ClosesOnlyMatchingRunWithoutChangingHistory(bool lost)
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        var probe = new Probe { Routed = true };
        RunBinding binding;
        await using (var first = await StartAsync(jobs, store, probe))
        {
            using var scope = first.Services.CreateScope();
            binding = await PrepareWithoutSendAsync(scope.ServiceProvider, lost);
        }
        await using var restarted = await StartAsync(jobs, store, probe);
        using var verify = restarted.Services.CreateScope();
        var services = verify.ServiceProvider;
        var db = services.GetRequiredService<DeliveryDbContext>();
        var history = db.Attempts.OrderBy(a => a.Id).Select(a => new { a.Id, a.Run, a.Outcome, a.DurationMs, a.ErrorCode });
        var original = await history.ToListAsync(Ct);
        var job = services.GetRequiredService<IJobsDbContext>().BackgroundJobs.Where(j => j.Id == binding.JobId);
        await job.ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Failed), Ct);
        await ScanAsync(services);
        Assert.Equal(lost ? "retrying" : "pending", (await db.Deliveries.AsNoTracking().SingleAsync(Ct)).Status);
        await job.ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.DeadLettered), Ct);
        await ScanAsync(services);
        await ScanAsync(services);
        await LateCallbackAsync(services, binding);
        var terminal = await db.Deliveries.AsNoTracking().SingleAsync(Ct);
        Assert.Equal("dead_lettered", terminal.Status);
        Assert.Equal(binding.Delivery, terminal.Identity);
        Assert.Equal(original, await history.ToListAsync(Ct));
        Assert.Empty(probe.Bodies);
        Assert.Equal(binding.Delivery.Run, await services.GetRequiredService<IJobsDbContext>().BackgroundJobs.CountAsync(Ct));
    }

    private static async Task<RunBinding> PrepareWithoutSendAsync(IServiceProvider services, bool lost)
    {
        var binding = await PlanAndOpenAsync(services, false, "TestChannelRun");
        var worker = services.GetRequiredService<IDeliveryWorkerPort>();
        var db = services.GetRequiredService<DeliveryDbContext>();
        if (lost)
        {
            Assert.NotNull(await worker.ClaimAsync(binding, Ct));
            Assert.Equal("lost", (await db.Attempts.AsNoTracking().SingleAsync(Ct)).Outcome);
            return binding;
        }
        var previous = await db.Attempts.AsNoTracking().SingleAsync(Ct);
        await worker.ReportAsync(new(binding, previous.Id), new SendOutcome.Sent(), Ct);
        var next = await services.GetRequiredService<IDeliveryPlanner>().ResendAsync(binding.Delivery, 95, Ct);
        var current = await db.Deliveries.AsNoTracking().SingleAsync(Ct);
        Assert.True(next.IsSuccess);
        return new(current.Identity, current.CurrentJobId!.Value) { JobType = "TestChannelRun" };
    }

    [Fact]
    public async Task Exhaustion_CallbackFirstThenSupersededRetry_PreservesResponseAndNewRun()
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        var probe = new Probe { Routed = true, Outcome = new SendOutcome.Retry("busy") { HttpStatus = 503 } };
        await using var node = await StartAsync(jobs, store, probe);
        using var scope = node.Services.CreateScope();
        var services = scope.ServiceProvider;
        var planner = services.GetRequiredService<IDeliveryPlanner>();
        var db = services.GetRequiredService<DeliveryDbContext>();
        var run = await planner.PlanAsync(_destination, Message("body"), Ct);
        var first = await FireRoutedJobAsync(services);
        var rows = services.GetRequiredService<IJobsDbContext>().BackgroundJobs;
        Assert.Equal(1, await rows.Where(j => j.Id == first.JobId && j.JobType == first.JobType)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.DeadLettered), Ct));
        var hook = services.GetServices<IJobDeadLetterHandler>().Single(h => h.JobType == first.JobType);
        await hook.OnDeadLetteredAsync(first, Ct);
        var terminal = await db.Deliveries.AsNoTracking().SingleAsync(Ct);
        Assert.Equal("dead_lettered", terminal.Status);
        Assert.Equal(503, terminal.LastHttpStatus);
        await planner.ResendAsync(run, 89, Ct);
        var advanced = await FireRoutedJobAsync(services);
        await hook.OnDeadLetteredAsync(first, Ct);
        await ScanAsync(services);
        Assert.Equal("retrying", (await db.Deliveries.AsNoTracking().SingleAsync(Ct)).Status);
        Assert.NotEqual(first.JobId, advanced.JobId);
        Assert.Equal(2, probe.Bodies.Count);
    }

    private static async Task<BackgroundJobContext> FireRoutedJobAsync(IServiceProvider services)
    {
        var row = await services.GetRequiredService<DeliveryDbContext>().Deliveries.AsNoTracking().SingleAsync(Ct);
        var job = Job(new(row.Identity, row.CurrentJobId!.Value) { JobType = "TestChannelRun" });
        Assert.IsType<JobOutcome.Retry>(await services.GetRequiredKeyedService<IBackgroundJobHandler>(job.JobType).ExecuteAsync(job, Ct));
        return job;
    }
}
