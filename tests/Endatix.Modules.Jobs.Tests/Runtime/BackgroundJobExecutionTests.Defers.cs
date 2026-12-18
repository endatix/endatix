using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.DependencyInjection;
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
}
