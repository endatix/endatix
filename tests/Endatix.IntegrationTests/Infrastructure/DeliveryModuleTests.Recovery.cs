using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.Modules.Delivery;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class DeliveryModuleTests
{
    [Theory]
    [InlineData(true, false, "unknown")]
    [InlineData(false, false, "lost")]
    [InlineData(false, true, "retry")]
    public async Task ReconcileAsync_MissedCallbackAfterRestart_SettlesOnlyProvenRun(
        bool atMostOnce, bool reportedRetry, string outcome)
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        var probe = new Probe { AtMostOnce = atMostOnce };
        RunBinding binding;
        await using (var node = await StartAsync(jobs, store, probe))
        {
            using var scope = node.Services.CreateScope();
            binding = await PlanAndOpenAsync(scope.ServiceProvider, reportedRetry);
        }
        await using var restarted = await StartAsync(jobs, store, probe);
        using var verify = restarted.Services.CreateScope();
        var services = verify.ServiceProvider;
        var db = services.GetRequiredService<DeliveryDbContext>();
        var jobRows = services.GetRequiredService<IJobsDbContext>().BackgroundJobs.Where(j => j.Id == binding.JobId);
        await ScanAsync(services);
        Assert.Equal(reportedRetry ? "retrying" : "sending", (await db.Deliveries.AsNoTracking().SingleAsync(Ct)).Status);
        await jobRows.ExecuteUpdateAsync(set => set.SetProperty(j => j.Status, JobStatus.DeadLettered), Ct);
        await Task.WhenAll(ScanAsync(services), ScanAsync(services));
        await LateCallbackAsync(services, binding);
        Assert.Equal(atMostOnce ? "unknown" : "dead_lettered", (await db.Deliveries.AsNoTracking().SingleAsync(Ct)).Status);
        Assert.Equal(outcome, (await db.Attempts.AsNoTracking().SingleAsync(Ct)).Outcome);
        Assert.Empty(probe.Bodies);
        Assert.Equal(1, await jobRows.CountAsync(Ct));
    }

    [Fact]
    public async Task ClaimAsync_BeforeEnqueueWriteBack_BindsOnlyExecutingTenantJobAndRun()
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var node = await StartAsync(jobs, store, new());
        using var scope = node.Services.CreateScope();
        var services = scope.ServiceProvider;
        var row = await services.GetRequiredService<DeliveryPlanning>().SaveAsync(_destination, Message("body"), Ct);
        var binding = new RunBinding(row.Identity, 76);
        var port = services.GetRequiredService<IDeliveryWorkerPort>();
        var writes = services.GetRequiredService<DeliveryWrites>();
        Assert.Null(await port.ClaimAsync(binding with { Delivery = row.Identity with { TenantId = 322 } }, Ct));
        var claim = Assert.IsType<DeliveryClaim>(await port.ClaimAsync(binding, Ct));
        Assert.False(await writes.BindAsync(binding with { JobId = 77 }, Ct));
        Assert.True(await writes.BindAsync(binding, Ct));
        var attempt = await port.OpenAttemptAsync(claim, new(), Ct);
        await port.ReportAsync(new(binding, attempt!.Value), new SendOutcome.Sent(), Ct);
        var next = await services.GetRequiredService<IDeliveryPlanner>().ResendAsync(binding.Delivery, 14, Ct);
        Assert.Null(await port.ClaimAsync(binding, Ct));
        Assert.Null(await port.OpenAttemptAsync(claim, new(), Ct));
        Assert.False(await writes.BindAsync(binding, Ct));
        await LateCallbackAsync(services, binding);
        var current = await services.GetRequiredService<DeliveryDbContext>().Deliveries.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(next.Value, current.Identity);
        Assert.NotEqual(binding.JobId, current.CurrentJobId);
        Assert.Equal("pending", current.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClaimAsync_OpenAttemptFromLostWorker_UsesTargetGuarantee(bool atMostOnce)
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        var probe = new Probe { AtMostOnce = atMostOnce };
        await using var node = await StartAsync(jobs, store, probe);
        using var scope = node.Services.CreateScope();
        var services = scope.ServiceProvider;
        var binding = await PlanAndOpenAsync(services, false);
        var db = services.GetRequiredService<DeliveryDbContext>();
        var job = Job(binding);
        var handler = services.GetServices<IBackgroundJobHandler>().Single(h => h.JobType == job.JobType);
        await handler.ExecuteAsync(job, Ct);
        var attempts = await db.Attempts.AsNoTracking().OrderBy(a => a.AttemptNo).ToListAsync(Ct);
        Assert.Equal(atMostOnce ? "unknown" : "lost", attempts[0].Outcome);
        Assert.Equal(atMostOnce ? 0 : 1, probe.Bodies.Count);
        Assert.Equal(atMostOnce ? "unknown" : "sent", (await db.Deliveries.AsNoTracking().SingleAsync(Ct)).Status);
    }

    private static async Task<RunBinding> PlanAndOpenAsync(IServiceProvider services, bool retry, string jobType = "DeliveryRun")
    {
        var run = await services.GetRequiredService<IDeliveryPlanner>().PlanAsync(_destination, Message("body"), Ct);
        var db = services.GetRequiredService<DeliveryDbContext>();
        var job = (await db.Deliveries.AsNoTracking().SingleAsync(Ct)).CurrentJobId!.Value;
        var binding = new RunBinding(run, job) { JobType = jobType };
        var port = services.GetRequiredService<IDeliveryWorkerPort>();
        var claim = Assert.IsType<DeliveryClaim>(await port.ClaimAsync(binding, Ct));
        var attempt = await port.OpenAttemptAsync(claim, new(), Ct);
        Assert.NotNull(attempt);
        if (retry)
        {
            await port.ReportAsync(new(binding, attempt.Value), new SendOutcome.Retry("transient"), Ct);
        }

        return binding;
    }

    private static BackgroundJobContext Job(RunBinding binding) => new(binding.JobId, binding.JobType,
        binding.Delivery.TenantId, BackgroundJobPayloadSerializer.Serialize(new RunPayload(binding.Delivery.DeliveryId, binding.Delivery.Run)), 2);

    private static async Task ScanAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        await scope.ServiceProvider.GetRequiredKeyedService<IRecurringJob>("DeliveryReconciliation").RunAsync(Ct);
    }

    private static Task LateCallbackAsync(IServiceProvider services, RunBinding binding) =>
        services.GetRequiredService<DeliveryExhaustion>().OnDeadLetteredAsync(Job(binding), Ct);
}
