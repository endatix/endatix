using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;
using static Endatix.Modules.Jobs.Tests.Runtime.JobExecutionTestHost;

namespace Endatix.Modules.Jobs.Tests.Runtime;

/// <summary>What the wrapper writes when a handler defers its job, and when a defer cannot be written at once.</summary>
public sealed partial class BackgroundJobExecutionTests
{
    [Fact]
    public async Task Execute_HandlerDefers_DefersTheAttemptAndWakesTheJobThen()
    {
        // Arrange
        var until = _outcomeNow.AddMinutes(15);
        var repository = LandingRepository();
        await using var provider = OutcomeServices(repository, new JobOutcome.Defer(until));
        var wakeups = CaptureWakeups(provider, []);

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert — the attempt is given back, not recorded as a failure.
        await repository.Received(1).TryDeferAsync(new AttemptRef(ProbeJob, 1), until.UtcDateTime, CancellationToken.None);
        await repository.DidNotReceiveWithAnyArgs().RecordFailedAttemptAsync(default, default, Arg.Any<CancellationToken>());
        wakeups.Should().ContainSingle().Which.At.Should().Be(until);
        provider.GetRequiredService<IJobMetrics>().Received(1).Record(JobLifecycleEvent.Deferred, ProbeJobType);
    }

    [Fact]
    public async Task Execute_HandlerDefers_LogsTheDeferWithItsTimeAndCount()
    {
        // Arrange
        var until = _outcomeNow.AddMinutes(15);
        var observed = new ObservedRun { Returns = new JobOutcome.Defer(until) };
        await using var provider = OutcomeServices(LandingRepository(), observed: observed);

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert
        observed.OutcomeLog.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Information
            && entry.Message.Contains($"Background job {JobId} ({ProbeJobType}) attempt 1 deferred until {until.UtcDateTime}")
            && entry.Message.Contains("defers so far: 1"));
    }

    [Fact]
    public async Task Execute_HandlerDefersToAPastTime_LogsTheTimeItGaveAsARetry()
    {
        // Arrange
        var given = _outcomeNow.AddMinutes(-10);
        var observed = new ObservedRun { Returns = new JobOutcome.Defer(given) };
        await using var provider = OutcomeServices(LandingRepository(), observed: observed);

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert
        observed.OutcomeLog.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Information
            && entry.Message.Contains($"Background job {JobId} ({ProbeJobType}) attempt 1 deferred to {given}")
            && entry.Message.Contains("counts as a retry"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Execute_HandlerDefersUnderFiveSeconds_DefersFiveSecondsAhead(int secondsFromNow)
    {
        // Arrange
        var repository = LandingRepository();
        await using var provider = OutcomeServices(repository, new JobOutcome.Defer(_outcomeNow.AddSeconds(secondsFromNow)));

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert
        await repository.Received(1).TryDeferAsync(
            new AttemptRef(ProbeJob, 1), _outcomeNow.AddSeconds(5).UtcDateTime, CancellationToken.None);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-600)]
    public async Task Execute_HandlerDefersToNowOrAPastTime_CountsAsARetryWithNoTime(int secondsFromNow)
    {
        // Arrange — the type's backoff sets the retry, as for a throw: base 30 s on the first attempt.
        var repository = LandingRepository();
        await using var provider = OutcomeServices(repository, new JobOutcome.Defer(_outcomeNow.AddSeconds(secondsFromNow)));

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert — the attempt is spent, not given back.
        await repository.DidNotReceiveWithAnyArgs().TryDeferAsync(default, default, Arg.Any<CancellationToken>());
        await ShouldHaveRecordedRetryAsync(repository, _outcomeNow.AddSeconds(30));
    }

    [Fact]
    public async Task Execute_HandlerDefersOnItsLastAttemptToAPastTime_DeadLetters()
    {
        // Arrange — the last of the default three attempts.
        var repository = LandingRepository(attempt: 3);
        await using var provider = OutcomeServices(repository, new JobOutcome.Defer(_outcomeNow.AddMinutes(-1)));

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert
        await repository.DidNotReceiveWithAnyArgs().TryDeferAsync(default, default, Arg.Any<CancellationToken>());
        provider.GetRequiredService<IJobMetrics>().Received(1).Record(JobLifecycleEvent.DeadLettered, ProbeJobType);
    }

    [Fact]
    public async Task Execute_HandlerAsksForRetryAfterADefer_CountsOnlyTheSpentAttempts()
    {
        // Arrange — the third claim of a job that deferred once: two attempts spent of three.
        var repository = LandingRepository(attempt: 3, deferCount: 1);
        var observed = new ObservedRun { Returns = new JobOutcome.Retry() };
        await using var provider = OutcomeServices(repository, observed: observed);

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert — the handler saw attempt 2, and the retry is written against the attempts the defer gave back.
        observed.AttemptCount.Should().Be(2);
        await repository.Received(1).RecordFailedAttemptAsync(
            new AttemptRef(ProbeJob, 3),
            Arg.Is<RetryableFailure>(failure => failure.DeferCount == 1
                && failure.Failure.ErrorMessage == BackgroundJobMessages.RETRY_REQUESTED),
            CancellationToken.None);
        provider.GetRequiredService<IJobMetrics>().Received(1).Record(JobLifecycleEvent.RetryScheduled, ProbeJobType);
    }

    [Fact]
    public async Task Execute_DeferCannotBeWritten_RefiresCarryingTheDeferWithItsTime()
    {
        // Arrange — every try of the defer's write fails.
        var until = _outcomeNow.AddMinutes(15);
        var repository = LandingRepository();
        repository.TryDeferAsync(new AttemptRef(ProbeJob, 1), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new TimeoutException("The database did not answer."));
        await using var provider = OutcomeServices(repository, new JobOutcome.Defer(until));
        var context = JobTriggerFiringOf(JobId);
        var stored = new List<ITrigger>();
        context.Scheduler.RescheduleJob(context.Trigger.Key, Arg.Do<ITrigger>(stored.Add), Arg.Any<CancellationToken>())
            .Returns(DateTimeOffset.UtcNow);

        // Act
        await RunAsync(provider, context);

        // Assert — the re-fire writes the defer rather than re-claiming the row, which would spend the attempt.
        var carried = UnsavedOutcome.Read(stored.Should().ContainSingle().Subject.JobDataMap).Outcome;
        carried!.Write.Should().Be(AttemptRowWrite.Deferred);
        carried.NextAttemptAt.Should().Be(until.UtcDateTime);
    }

    [Fact]
    public async Task Execute_FiringCarriesADefer_DefersAtItsTimeWithoutClaimingOrRunning()
    {
        // Arrange
        var until = _outcomeNow.AddMinutes(15).UtcDateTime;
        var observed = new ObservedRun();
        var repository = LandingRepository(attempt: 2);
        await using var provider = OutcomeServices(repository, observed: observed);
        var deferred = new UnsavedOutcome(2, AttemptRowWrite.Deferred, null, _outcomeNow.UtcDateTime, _outcomeNow.UtcDateTime)
        {
            NextAttemptAt = until,
        };
        var wakeups = CaptureWakeups(provider, []);

        // Act
        await RunAsync(provider, FiringCarrying(JobTriggerFiringOf(JobId), deferred));

        // Assert
        await repository.Received(1).TryDeferAsync(new AttemptRef(ProbeJob, 2), until, CancellationToken.None);
        await repository.DidNotReceiveWithAnyArgs().TryClaimAsync(default!, Arg.Any<CancellationToken>());
        observed.ContextTenantId.Should().Be(-1);
        wakeups.Should().ContainSingle().Which.At.Should().Be(new DateTimeOffset(until));
    }

    [Fact]
    public async Task Execute_FiringCarriesADeferWhoseTimePassed_DefersFiveSecondsAhead()
    {
        // Arrange — the database was away past the defer's time.
        var repository = LandingRepository(attempt: 2);
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var deferred = new UnsavedOutcome(2, AttemptRowWrite.Deferred, null, _outcomeNow.UtcDateTime, _outcomeNow.UtcDateTime)
        {
            NextAttemptAt = _outcomeNow.AddMinutes(-1).UtcDateTime,
        };

        // Act
        await RunAsync(provider, FiringCarrying(JobTriggerFiringOf(JobId), deferred));

        // Assert
        await repository.Received(1).TryDeferAsync(
            new AttemptRef(ProbeJob, 2), _outcomeNow.AddSeconds(5).UtcDateTime, CancellationToken.None);
    }

    [Fact]
    public async Task Execute_FiringCarriesADeferAndRefireRejected_WritesTheDeferInsteadOfDeadLettering()
    {
        // Arrange — the carried defer cannot be written at first, and the scheduler refuses carrying it again.
        var until = _outcomeNow.AddMinutes(15).UtcDateTime;
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository.TryDeferAsync(new AttemptRef(ProbeJob, MaxAttempts), until, Arg.Any<CancellationToken>())
            .Returns(LandsAfterFailing(OneFiringOfWrites));
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var deferred = new UnsavedOutcome(MaxAttempts, AttemptRowWrite.Deferred, null, CarriedClaimedAt, CarriedEndedAt)
        {
            NextAttemptAt = until,
        };
        var context = FiringCarrying(JobTriggerFiringOf(JobId), deferred);
        RejectEveryTrigger(context.Scheduler);

        // Act
        await ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider)
            .Execute(context, TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(WritePatience, TestContext.Current.CancellationToken);

        // Assert — the attempt is still given back, not dead-lettered as the last one.
        await repository.Received(OneFiringOfWrites + 1)
            .TryDeferAsync(new AttemptRef(ProbeJob, MaxAttempts), until, CancellationToken.None);
        await repository.DidNotReceiveWithAnyArgs().TryDeadLetterAsync(default, default, TestContext.Current.CancellationToken);
        provider.GetRequiredService<IJobMetrics>().Received(1).Record(JobLifecycleEvent.Deferred, ProbeJobType);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_FiringCarriesADeferTheRowNoLongerWaitsFor_StoresTheJobsTriggerAtTheDeferTimeWithoutClaiming(
        bool recovering)
    {
        // Arrange — the defer's first write committed although its client saw it fail, so the row is already Pending,
        // and this re-fire took the place of the trigger that write moved; Quartz may also be recovering the re-fire.
        var until = _outcomeNow.AddMinutes(15);
        var repository = LandingRepository(attempt: 2);
        repository.TryDeferAsync(new AttemptRef(ProbeJob, 1), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(false);
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobAttemptState(JobStatus.Pending, 1, until.UtcDateTime));
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var deferred = new UnsavedOutcome(1, AttemptRowWrite.Deferred, null, _outcomeNow.UtcDateTime, _outcomeNow.UtcDateTime)
        {
            NextAttemptAt = until.UtcDateTime,
        };
        var context = FiringCarrying(JobTriggerFiringOf(JobId), deferred);
        context.Recovering.Returns(recovering);
        var stored = new List<ITrigger>();
        context.Scheduler.RescheduleJob(context.Trigger.Key, Arg.Do<ITrigger>(stored.Add), Arg.Any<CancellationToken>())
            .Returns(until);

        // Act
        await RunAsync(provider, context);

        // Assert — the job waits for the defer's time again, on a plain trigger that only claims a waiting row.
        await repository.DidNotReceiveWithAnyArgs().TryClaimAsync(default!, Arg.Any<CancellationToken>());
        var trigger = stored.Should().ContainSingle().Subject;
        trigger.StartTimeUtc.Should().Be(until);
        trigger.JobDataMap.ContainsKey(BackgroundJobExecution.ReclaimKey).Should().BeFalse();
        trigger.JobDataMap.ContainsKey(UnsavedOutcome.DataKey).Should().BeFalse();
    }

    [Fact]
    public async Task Execute_RefusedRefireFindsItsCarriedDeferSettledAndThePlainTriggerRefusedToo_DeadLettersTheWaitingRow()
    {
        // Arrange — the defer committed although its client saw it fail, and the scheduler refuses every trigger.
        var repository = RowMovedOnAfterFailedTries();
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>()).Returns(new JobAttemptState(JobStatus.Pending, MaxAttempts, CarriedDefer().NextAttemptAt));
        repository.TryDeadLetterAsync(Arg.Any<UnfinishedRow>(), Arg.Any<AttemptFailure>(), Arg.Any<CancellationToken>()).Returns(true);
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var context = FiringCarrying(JobTriggerFiringOf(JobId), CarriedDefer());
        RejectEveryTrigger(context.Scheduler);

        // Act
        await RunUntilSettledAsync(provider, context);

        // Assert — dead-lettered as a job no trigger can be stored for, not left Pending with nothing to wake it.
        await repository.Received(1).TryDeadLetterAsync(
            new UnfinishedRow(new ReclaimableJob(JobId, ProbeJobType), JobStatus.Pending, MaxAttempts),
            Arg.Is<AttemptFailure>(failure => failure.ErrorMessage == BackgroundJobMessages.RefireRefused),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_RefusedRefireFindsItsCarriedDeferTakenOverByAnotherAttempt_LeavesTheRowToIt()
    {
        // Arrange
        var repository = RowMovedOnAfterFailedTries();
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>()).Returns(new JobAttemptState(JobStatus.Processing, MaxAttempts + 1));
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var context = FiringCarrying(JobTriggerFiringOf(JobId), CarriedDefer());
        RejectEveryTrigger(context.Scheduler);

        // Act
        await RunUntilSettledAsync(provider, context);

        // Assert
        await repository.DidNotReceiveWithAnyArgs().TryDeadLetterAsync(default!, default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_RefusedRefireFindsItsCarriedDeferSettled_StoresThePlainTriggerAtTheDeferTime()
    {
        // Arrange — only a trigger carrying the outcome is refused, as when its data cannot be serialized.
        var repository = RowMovedOnAfterFailedTries();
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobAttemptState(JobStatus.Pending, MaxAttempts, CarriedDefer().NextAttemptAt));
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var carried = CarriedDefer();
        var context = FiringCarrying(JobTriggerFiringOf(JobId), carried);
        context.Scheduler.Exists(Arg.Any<JobKey>(), Arg.Any<CancellationToken>()).Returns(true);
        var stored = new List<ITrigger>();
        context.Scheduler
            .ScheduleJob(Arg.Any<ITrigger>(), Arg.Any<ScheduleJobOptions>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<DateTimeOffset>>(call =>
            {
                var trigger = call.Arg<ITrigger>();
                if (trigger.JobDataMap.ContainsKey(UnsavedOutcome.DataKey))
                {
                    throw new SchedulerException("The trigger could not be stored.");
                }

                stored.Add(trigger);
                return new ValueTask<DateTimeOffset>(trigger.StartTimeUtc);
            });

        // Act
        await RunUntilSettledAsync(provider, context);

        // Assert
        var wake = stored.Should().ContainSingle().Subject;
        wake.StartTimeUtc.Should().Be(new DateTimeOffset(carried.NextAttemptAt!.Value, TimeSpan.Zero));
        wake.JobDataMap.ContainsKey(BackgroundJobExecution.ReclaimKey).Should().BeFalse();
        await repository.DidNotReceiveWithAnyArgs().TryDeadLetterAsync(default!, default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_RefusedRefireCarriesADeferWhileANewerAttemptRuns_StoresNoWakeAndLeavesTheRowToIt()
    {
        // Arrange — the defer committed, its trigger fired and attempt 2 is running; every trigger is refused.
        var repository = LandingRepository(attempt: 2);
        repository.TryDeferAsync(new AttemptRef(ProbeJob, 1), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(false);
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>()).Returns(new JobAttemptState(JobStatus.Processing, 2));
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var deferred = new UnsavedOutcome(1, AttemptRowWrite.Deferred, null, _outcomeNow.UtcDateTime, _outcomeNow.UtcDateTime)
        {
            NextAttemptAt = _outcomeNow.AddMinutes(15).UtcDateTime,
        };
        var context = FiringCarrying(JobTriggerFiringOf(JobId), deferred);
        RejectEveryTrigger(context.Scheduler);

        // Act
        await RunUntilSettledAsync(provider, context);

        // Assert — no wake is stored for a row the defer no longer holds, and the row is not dead-lettered.
        context.Scheduler.ReceivedCalls()
            .Count(call => call.GetMethodInfo().Name == nameof(IScheduler.ScheduleJob)
                && !((ITrigger)call.GetArguments()[0]!).JobDataMap.ContainsKey(UnsavedOutcome.DataKey))
            .Should().Be(0);
        await repository.DidNotReceiveWithAnyArgs().TryDeadLetterAsync(default!, default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_RefusedRefireFindsItsCarriedDeferSettledAndTheDatabaseFailsTheWakeOnce_StoresItWithoutDeadLettering()
    {
        // Arrange — the trigger carrying the outcome is refused; the plain trigger's first store fails in the database.
        var repository = RowMovedOnAfterFailedTries();
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>()).Returns(new JobAttemptState(JobStatus.Pending, MaxAttempts, CarriedDefer().NextAttemptAt));
        repository.TryDeadLetterAsync(Arg.Any<UnfinishedRow>(), Arg.Any<AttemptFailure>(), Arg.Any<CancellationToken>()).Returns(true);
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var carried = CarriedDefer();
        var context = FiringCarrying(JobTriggerFiringOf(JobId), carried);
        context.Scheduler.Exists(Arg.Any<JobKey>(), Arg.Any<CancellationToken>()).Returns(true);
        var plainStores = 0;
        var stored = new List<ITrigger>();
        context.Scheduler
            .ScheduleJob(Arg.Any<ITrigger>(), Arg.Any<ScheduleJobOptions>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<DateTimeOffset>>(call =>
            {
                var trigger = call.Arg<ITrigger>();
                if (trigger.JobDataMap.ContainsKey(UnsavedOutcome.DataKey))
                {
                    throw new SchedulerException("The trigger could not be stored.");
                }

                if (++plainStores == 1)
                {
                    throw new JobPersistenceException("The store failed.", new TransientDbException());
                }

                stored.Add(trigger);
                return new ValueTask<DateTimeOffset>(trigger.StartTimeUtc);
            });

        // Act
        await RunUntilSettledAsync(provider, context);

        // Assert
        stored.Should().ContainSingle().Which.StartTimeUtc.Should().Be(new DateTimeOffset(carried.NextAttemptAt!.Value, TimeSpan.Zero));
        await repository.DidNotReceiveWithAnyArgs().TryDeadLetterAsync(default!, default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_RefusedRefireFindsItsCarriedDeferSettledAsTheSchedulerStops_LeavesTheRowForRecovery()
    {
        // Arrange — the plain trigger is refused because the scheduler has just shut down.
        var repository = RowMovedOnAfterFailedTries();
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>()).Returns(new JobAttemptState(JobStatus.Pending, MaxAttempts, CarriedDefer().NextAttemptAt));
        repository.TryDeadLetterAsync(Arg.Any<UnfinishedRow>(), Arg.Any<AttemptFailure>(), Arg.Any<CancellationToken>()).Returns(true);
        await using var provider = OutcomeServices(repository, observed: new ObservedRun());
        var context = FiringCarrying(JobTriggerFiringOf(JobId), CarriedDefer());
        context.Scheduler.Exists(Arg.Any<JobKey>(), Arg.Any<CancellationToken>()).Returns(true);
        var shutDown = false;
        context.Scheduler.Status.Returns(_ => shutDown ? SchedulerStatus.Shutdown : SchedulerStatus.Running);
        context.Scheduler
            .ScheduleJob(Arg.Any<ITrigger>(), Arg.Any<ScheduleJobOptions>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<DateTimeOffset>>(call =>
            {
                shutDown |= !call.Arg<ITrigger>().JobDataMap.ContainsKey(UnsavedOutcome.DataKey);
                throw new SchedulerException("The trigger could not be stored.");
            });

        // Act
        await RunUntilSettledAsync(provider, context);

        // Assert
        await repository.DidNotReceiveWithAnyArgs().TryDeadLetterAsync(default!, default!, Arg.Any<CancellationToken>());
    }

    private static UnsavedOutcome CarriedDefer() =>
        new(MaxAttempts, AttemptRowWrite.Deferred, null, CarriedClaimedAt, CarriedEndedAt)
        {
            NextAttemptAt = _outcomeNow.AddMinutes(15).UtcDateTime,
        };

    // The defer's write throws for a firing's worth of tries, so the firing tries to re-fire, then finds the row moved on.
    private static IBackgroundJobStateRepository RowMovedOnAfterFailedTries()
    {
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        var tries = 0;
        repository.TryDeferAsync(new AttemptRef(ProbeJob, MaxAttempts), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++tries > OneFiringOfWrites ? Task.FromResult(false) : throw new TimeoutException("The database did not answer."));
        return repository;
    }

    private static Task RunUntilSettledAsync(ServiceProvider provider, IJobExecutionContext context) =>
        ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider)
            .Execute(context, TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(WritePatience, TestContext.Current.CancellationToken);
}
