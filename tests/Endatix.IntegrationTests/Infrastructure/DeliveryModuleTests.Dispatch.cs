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
    public async Task Dispatch_AfterInterruptedResendAndUnblock_RecoversOriginalIntent(bool afterEnqueue)
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        var probe = new Probe();
        var interrupted = afterEnqueue ? Interruption.AfterEnqueue : Interruption.BeforeEnqueue;
        await using (var first = await StartAsync(jobs, store, probe))
        {
            using var scope = first.Services.CreateScope();
            var planner = scope.ServiceProvider.GetRequiredService<IDeliveryPlanner>();
            var run = await planner.PlanAsync(_destination, Message("snapshot"), Ct);
            await ExecuteAsync(scope.ServiceProvider);
            probe.Interrupt = interrupted;
            await Assert.ThrowsAsync<InterruptedDispatch>(() => planner.ResendAsync(run, 77, Ct));
            await AssertUnboundAsync(scope.ServiceProvider, 2, 77);
        }

        await using (var second = await StartAsync(jobs, store, probe))
        {
            await RecoverAsync(second.Services, 2);
            using var scope = second.Services.CreateScope();
            probe.Outcome = new SendOutcome.Block("disconnected");
            await ExecuteAsync(scope.ServiceProvider);
            var db = scope.ServiceProvider.GetRequiredService<DeliveryDbContext>();
            Assert.Equal(77, (await db.Attempts.SingleAsync(a => a.Run == 2, Ct)).TriggeredByUserId);
            probe.Interrupt = interrupted;
            await Assert.ThrowsAsync<InterruptedDispatch>(() => scope.ServiceProvider.GetRequiredService<IDeliveryPlanner>()
                .UnblockAsync(_destination.Producer, Ct));
            await AssertUnboundAsync(scope.ServiceProvider, 3, null);
        }

        await using var third = await StartAsync(jobs, store, probe);
        await RecoverAsync(third.Services, 3);
        await VerifyRecoveredUnblockAsync(third.Services, probe);
    }

    private static async Task AssertUnboundAsync(IServiceProvider services, int run, long? userId)
    {
        var db = services.GetRequiredService<DeliveryDbContext>();
        var row = await db.Deliveries.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(run, row.Run);
        Assert.Null(row.CurrentJobId);
        Assert.Equal(userId, row.CurrentRunResendUserId);
        Assert.False(await db.Attempts.AnyAsync(a => a.Run == run, Ct));
    }

    private static async Task RecoverAsync(IServiceProvider services, int expectedJobs)
    {
        await Task.WhenAll(DispatchAsync(services), DispatchAsync(services));
        await DispatchAsync(services);
        using var scope = services.CreateScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobsDbContext>();
        Assert.Equal(expectedJobs, await jobs.BackgroundJobs.CountAsync(Ct));
        var row = await scope.ServiceProvider.GetRequiredService<DeliveryDbContext>().Deliveries.AsNoTracking().SingleAsync(Ct);
        var current = await jobs.BackgroundJobs.SingleAsync(j => j.Id == row.CurrentJobId, Ct);
        Assert.Equal(row.CurrentRunResendUserId, current.CreatedByUserId);
    }

    private static async Task DispatchAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        await scope.ServiceProvider.GetRequiredKeyedService<IRecurringJob>("DeliveryDispatch").RunAsync(Ct);
    }

    private static async Task VerifyRecoveredUnblockAsync(IServiceProvider services, Probe probe)
    {
        using var scope = services.CreateScope();
        probe.Outcome = new SendOutcome.Sent();
        await ExecuteAsync(scope.ServiceProvider);
        await ExecuteAsync(scope.ServiceProvider);
        var db = scope.ServiceProvider.GetRequiredService<DeliveryDbContext>();
        var logs = await db.Attempts.AsNoTracking().OrderBy(a => a.AttemptNo).ToListAsync(Ct);
        Assert.Equal(3, logs.Count);
        Assert.Equal(77, logs[1].TriggeredByUserId);
        Assert.True(logs[1].IsManualResend);
        Assert.Null(logs[2].TriggeredByUserId);
        Assert.False(logs[2].IsManualResend);
        Assert.Equal(3, probe.Bodies.Count);
    }

    private enum Interruption { None, BeforeEnqueue, AfterEnqueue }
    private sealed class InterruptedDispatch : Exception;

    private sealed class InterruptibleQueue(IBackgroundJobQueue queue, Probe probe) : IBackgroundJobQueue
    {
        public async Task<long> EnqueueAsync(BackgroundJobRequest request, CancellationToken cancellationToken = default)
        {
            Interrupt(Interruption.BeforeEnqueue);
            var id = await queue.EnqueueAsync(request, cancellationToken);
            Interrupt(Interruption.AfterEnqueue);
            return id;
        }

        public async Task<IReadOnlyList<long>> EnqueueManyAsync(IReadOnlyList<BackgroundJobRequest> requests, CancellationToken cancellationToken = default)
        {
            Interrupt(Interruption.BeforeEnqueue);
            var ids = await queue.EnqueueManyAsync(requests, cancellationToken);
            if (probe.RunBeforeBatchReturns is { } run)
            {
                probe.RunBeforeBatchReturns = null;
                Assert.Equal(100, ids.Count);
                var request = requests[0];
                await run(new(ids[0], request.JobType, request.Scope, request.PayloadJson, 1));
            }
            Interrupt(Interruption.AfterEnqueue);
            return ids;
        }

        private void Interrupt(Interruption point)
        {
            if (probe.Interrupt == point)
            {
                probe.Interrupt = Interruption.None;
                throw new InterruptedDispatch();
            }
        }
    }
}
