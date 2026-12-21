using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Quartz;
using static Endatix.Modules.Jobs.Tests.Runtime.JobExecutionTestHost;

namespace Endatix.Modules.Jobs.Tests.Runtime;

/// <summary>What a late firing that carries a defer does to a row a newer attempt has moved on.</summary>
public sealed partial class BackgroundJobExecutionTests
{
    [Fact]
    public async Task Execute_RefusedRefireFindsItsCarriedDeferRetryingUnderANewerAttempt_LeavesTheRowToIt()
    {
        // Arrange — after the defer committed, attempt 4 ran and left the row Retrying with its own trigger.
        var repository = RowMovedOnAfterFailedTries();
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobAttemptState(JobStatus.Retrying, MaxAttempts + 1));
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var context = FiringCarrying(JobTriggerFiringOf(JobId), CarriedDefer());
        RejectEveryTrigger(context.Scheduler);

        // Act
        await RunUntilSettledAsync(provider, context);

        // Assert
        await repository.DidNotReceiveWithAnyArgs().TryDeadLetterAsync(default!, default!, Arg.Any<CancellationToken>());
    }

    public static TheoryData<JobStatus> RowsANewerAttemptMovedOn => new() { JobStatus.Retrying, JobStatus.Completed };

    [Theory]
    [MemberData(nameof(RowsANewerAttemptMovedOn))]
    public async Task Execute_LateFiringCarriesADeferANewerAttemptMovedOn_LeavesTheJobsTriggerAlone(JobStatus movedTo)
    {
        // Arrange — attempt 1's defer committed, attempt 2 then ran and moved the trigger or finished the job, and a
        // late firing of the re-fire carrying the defer runs only now.
        var repository = LandingRepository(attempt: 2);
        repository.TryDeferAsync(new AttemptRef(ProbeJob, 1), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(false);
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobAttemptState(movedTo, 2, _outcomeNow.AddHours(1).UtcDateTime));
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var context = FiringCarrying(JobTriggerFiringOf(JobId), DeferOfAttemptOne());

        // Act
        await RunAsync(provider, context);

        // Assert
        TriggerStores(context.Scheduler).Should().Be(0);
    }

    [Fact]
    public async Task Execute_RefusedRefireFindsItsCarriedDeferMovedOnByANewerAttempt_StoresNoWake()
    {
        // Arrange — only a trigger carrying the outcome is refused; attempt 4 has since left the row Retrying.
        var repository = RowMovedOnAfterFailedTries();
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobAttemptState(JobStatus.Retrying, MaxAttempts + 1, _outcomeNow.AddHours(1).UtcDateTime));
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var context = FiringCarrying(JobTriggerFiringOf(JobId), CarriedDefer());
        RefuseOnlyCarryingTriggers(context.Scheduler);

        // Act
        await RunUntilSettledAsync(provider, context);

        // Assert
        context.Scheduler.ReceivedCalls()
            .Count(call => call.GetMethodInfo().Name == nameof(IScheduler.ScheduleJob)
                && !((ITrigger)call.GetArguments()[0]!).JobDataMap.ContainsKey(UnsavedOutcome.DataKey))
            .Should().Be(0);
        await repository.DidNotReceiveWithAnyArgs().TryDeadLetterAsync(default!, default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_LateFiringCarriesADeferAndTheRowCannotBeRead_RefiresCarryingItAgain()
    {
        // Arrange
        var repository = LandingRepository(attempt: 2);
        repository.TryDeferAsync(new AttemptRef(ProbeJob, 1), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(false);
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>())
            .Returns<Task<JobAttemptState?>>(_ => throw new TimeoutException("The database did not answer."));
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var context = FiringCarrying(JobTriggerFiringOf(JobId), DeferOfAttemptOne());
        var stored = new List<ITrigger>();
        context.Scheduler.RescheduleJob(context.Trigger.Key, Arg.Do<ITrigger>(stored.Add), Arg.Any<CancellationToken>())
            .Returns(_outcomeNow);

        // Act
        await RunAsync(provider, context);

        // Assert
        stored.Should().ContainSingle().Which.JobDataMap.ContainsKey(UnsavedOutcome.DataKey).Should().BeTrue();
    }

    private static UnsavedOutcome DeferOfAttemptOne() =>
        new(1, AttemptRowWrite.Deferred, null, _outcomeNow.UtcDateTime, _outcomeNow.UtcDateTime)
        {
            NextAttemptAt = _outcomeNow.AddMinutes(15).UtcDateTime,
        };

    private static int TriggerStores(IScheduler scheduler) =>
        scheduler.ReceivedCalls().Count(call =>
            call.GetMethodInfo().Name is nameof(IScheduler.ScheduleJob) or nameof(IScheduler.RescheduleJob));

    private static void RefuseOnlyCarryingTriggers(IScheduler scheduler)
    {
        scheduler.Exists(Arg.Any<JobKey>(), Arg.Any<CancellationToken>()).Returns(true);
        scheduler
            .ScheduleJob(Arg.Any<ITrigger>(), Arg.Any<ScheduleJobOptions>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<DateTimeOffset>>(call => call.Arg<ITrigger>().JobDataMap.ContainsKey(UnsavedOutcome.DataKey)
                ? throw new SchedulerException("The trigger could not be stored.")
                : new ValueTask<DateTimeOffset>(call.Arg<ITrigger>().StartTimeUtc));
    }
}
