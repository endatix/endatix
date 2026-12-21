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

    [Fact]
    public async Task Execute_LateFiringCarriesADeferThatLandedLaterThanItsTime_WakesTheJobAtTheRowsTime()
    {
        // Arrange — a slow try kept the retry distance, so the defer landed later than the time the outcome carries.
        var landedAt = DeferOfAttemptOne().NextAttemptAt!.Value.AddSeconds(3);
        var repository = LandingRepository(attempt: 2);
        repository.TryDeferAsync(new AttemptRef(ProbeJob, 1), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(false);
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobAttemptState(JobStatus.Pending, 1, landedAt));
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var context = FiringCarrying(JobTriggerFiringOf(JobId), DeferOfAttemptOne());
        var stored = new List<ITrigger>();
        context.Scheduler.RescheduleJob(context.Trigger.Key, Arg.Do<ITrigger>(stored.Add), Arg.Any<CancellationToken>())
            .Returns(_outcomeNow);

        // Act
        await RunAsync(provider, context);

        // Assert
        stored.Should().ContainSingle().Which.StartTimeUtc.Should().Be(new DateTimeOffset(landedAt, TimeSpan.Zero));
    }

    [Fact]
    public async Task Execute_RefusedRefireFindsItsCarriedDeferLandedLaterThanItsTime_StoresTheWakeAtTheRowsTime()
    {
        // Arrange
        var landedAt = CarriedDefer().NextAttemptAt!.Value.AddSeconds(3);
        var repository = RowMovedOnAfterFailedTries();
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobAttemptState(JobStatus.Pending, MaxAttempts, landedAt));
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var context = FiringCarrying(JobTriggerFiringOf(JobId), CarriedDefer());
        RefuseOnlyCarryingTriggers(context.Scheduler);

        // Act
        await RunUntilSettledAsync(provider, context);

        // Assert
        PlainTriggersStored(context.Scheduler).Should().ContainSingle()
            .Which.StartTimeUtc.Should().Be(new DateTimeOffset(landedAt, TimeSpan.Zero));
        await repository.DidNotReceiveWithAnyArgs().TryDeadLetterAsync(default!, default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_RefusedRefireFindsItsCarriedDeferLandedThenMovedOnBeforeTheDeadLetter_LeavesTheRowToTheNewerAttempt()
    {
        // Arrange — the row waits on the defer when the write is judged, and a newer attempt has left it waiting on
        // its own retry by the time the refused wake would dead-letter it.
        var until = CarriedDefer().NextAttemptAt!.Value;
        var repository = RowMovedOnAfterFailedTries();
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(
                new JobAttemptState(JobStatus.Pending, MaxAttempts, until),
                new JobAttemptState(JobStatus.Pending, MaxAttempts + 1, until.AddMinutes(1)));
        repository.TryDeadLetterAsync(Arg.Any<UnfinishedRow>(), Arg.Any<AttemptFailure>(), Arg.Any<CancellationToken>()).Returns(true);
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var context = FiringCarrying(JobTriggerFiringOf(JobId), CarriedDefer());
        RejectEveryTrigger(context.Scheduler);

        // Act
        await RunUntilSettledAsync(provider, context);

        // Assert
        await repository.DidNotReceiveWithAnyArgs().TryDeadLetterAsync(default!, default!, Arg.Any<CancellationToken>());
    }

    private static UnsavedOutcome DeferOfAttemptOne() =>
        new(1, AttemptRowWrite.Deferred, null, _outcomeNow.UtcDateTime, _outcomeNow.UtcDateTime)
        {
            NextAttemptAt = _outcomeNow.AddMinutes(15).UtcDateTime,
        };

    private static int TriggerStores(IScheduler scheduler) =>
        scheduler.ReceivedCalls().Count(call =>
            call.GetMethodInfo().Name is nameof(IScheduler.ScheduleJob) or nameof(IScheduler.RescheduleJob));

    private static IEnumerable<ITrigger> PlainTriggersStored(IScheduler scheduler) =>
        scheduler.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IScheduler.ScheduleJob))
            .Select(call => (ITrigger)call.GetArguments()[0]!)
            .Where(trigger => !trigger.JobDataMap.ContainsKey(UnsavedOutcome.DataKey));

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
