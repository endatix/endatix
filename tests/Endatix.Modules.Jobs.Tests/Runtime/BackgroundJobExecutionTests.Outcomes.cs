using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Quartz;
using static Endatix.Modules.Jobs.Tests.Runtime.JobExecutionTestHost;

namespace Endatix.Modules.Jobs.Tests.Runtime;

/// <summary>What the wrapper writes for each outcome a handler returns, and what it asks the wake-up for.</summary>
public sealed partial class BackgroundJobExecutionTests
{
    private static readonly DateTimeOffset OutcomeNow = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Execute_HandlerDefers_DefersTheAttemptAndWakesTheJobThen()
    {
        // Arrange
        var until = OutcomeNow.AddMinutes(15);
        var repository = ClaimingRepository(attempt: 1);
        repository.TryDeferAsync(new AttemptRef(JobId, 1), Arg.Any<JobDeferral>(), Arg.Any<CancellationToken>()).Returns(true);
        await using var provider = OutcomeServices(repository, new JobOutcome.Defer(until));
        var wakeups = CaptureWakeups(provider, []);

        // Act
        await ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider)
            .Execute(JobTriggerFiringOf(JobId), TestContext.Current.CancellationToken);

        // Assert — the attempt is given back, not recorded as a failure.
        await repository.Received(1).TryDeferAsync(
            new AttemptRef(JobId, 1), new JobDeferral(until.UtcDateTime), CancellationToken.None);
        await repository.DidNotReceiveWithAnyArgs().RecordFailedAttemptAsync(default, default, Arg.Any<CancellationToken>());
        wakeups.Should().ContainSingle().Which.At.Should().Be(until);
        provider.GetRequiredService<IJobMetrics>().Received(1).Record(JobLifecycleEvent.Deferred, ProbeJobType);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-600)]
    public async Task Execute_HandlerDefersToNowOrAPastTime_CountsAsARetryWithNoTime(int secondsFromNow)
    {
        // Arrange — the type's backoff sets the retry, as for a throw: base 30 s on the first attempt.
        var repository = ClaimingRepository(attempt: 1);
        repository.RecordFailedAttemptAsync(new AttemptRef(JobId, 1), Arg.Any<RetryableFailure>(), Arg.Any<CancellationToken>())
            .Returns(true);
        await using var provider = OutcomeServices(repository, new JobOutcome.Defer(OutcomeNow.AddSeconds(secondsFromNow)));

        // Act
        await ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider)
            .Execute(JobTriggerFiringOf(JobId), TestContext.Current.CancellationToken);

        // Assert — the attempt is spent, not given back.
        await repository.DidNotReceiveWithAnyArgs().TryDeferAsync(default, default, Arg.Any<CancellationToken>());
        await repository.Received(1).RecordFailedAttemptAsync(
            new AttemptRef(JobId, 1),
            Arg.Is<RetryableFailure>(failure => failure.NextAttemptAt == OutcomeNow.AddSeconds(30).UtcDateTime
                && failure.Failure.ErrorMessage == BackgroundJobMessages.RetryRequested),
            CancellationToken.None);
    }

    [Fact]
    public async Task Execute_HandlerAsksForRetryAtATime_RecordsTheRetryForThatTime()
    {
        // Arrange
        var at = OutcomeNow.AddHours(2);
        var repository = ClaimingRepository(attempt: 1);
        repository.RecordFailedAttemptAsync(new AttemptRef(JobId, 1), Arg.Any<RetryableFailure>(), Arg.Any<CancellationToken>())
            .Returns(true);
        await using var provider = OutcomeServices(repository, new JobOutcome.Retry(at));
        var wakeups = CaptureWakeups(provider, []);

        // Act
        await ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider)
            .Execute(JobTriggerFiringOf(JobId), TestContext.Current.CancellationToken);

        // Assert
        await repository.Received(1).RecordFailedAttemptAsync(
            new AttemptRef(JobId, 1),
            Arg.Is<RetryableFailure>(failure => failure.NextAttemptAt == at.UtcDateTime
                && failure.Failure.ErrorMessage == BackgroundJobMessages.RetryRequested),
            CancellationToken.None);
        wakeups.Should().ContainSingle().Which.At.Should().Be(at);
    }

    [Fact]
    public async Task Execute_HandlerAsksForRetryAtATimeAlreadyPast_IsDueNow()
    {
        // Arrange
        var repository = ClaimingRepository(attempt: 1);
        repository.RecordFailedAttemptAsync(new AttemptRef(JobId, 1), Arg.Any<RetryableFailure>(), Arg.Any<CancellationToken>())
            .Returns(true);
        await using var provider = OutcomeServices(repository, new JobOutcome.Retry(OutcomeNow.AddDays(-1)));

        // Act
        await ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider)
            .Execute(JobTriggerFiringOf(JobId), TestContext.Current.CancellationToken);

        // Assert
        await repository.Received(1).RecordFailedAttemptAsync(
            new AttemptRef(JobId, 1),
            Arg.Is<RetryableFailure>(failure => failure.NextAttemptAt == OutcomeNow.UtcDateTime),
            CancellationToken.None);
    }

    [Fact]
    public async Task Execute_HandlerAsksForRetryWithAttemptsSpent_DeadLettersAndCallsTheDeadLetterHandler()
    {
        // Arrange — the last attempt; the job had deferred once, which does not count.
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository.TryClaimAsync(ClaimOfJob(recovering: false), Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", 4, null, JobStatus.Processing, DeferCount: 1));
        repository.RecordFailedAttemptAsync(new AttemptRef(JobId, 4), Arg.Any<RetryableFailure>(), Arg.Any<CancellationToken>())
            .Returns(true);
        repository.ReadJobAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", 4, null, JobStatus.DeadLettered, DeferCount: 1));
        var deadLetters = Substitute.For<IJobDeadLetterHandler>();
        deadLetters.JobType.Returns(ProbeJobType);
        await using var provider = OutcomeServices(repository, new JobOutcome.Retry(), deadLetters);

        // Act
        await ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider)
            .Execute(JobTriggerFiringOf(JobId), TestContext.Current.CancellationToken);

        // Assert — three attempts spent of three; the wake-up is not moved for a job that will not run again.
        await provider.GetRequiredService<IJobWakeup>().DidNotReceiveWithAnyArgs()
            .RescheduleAndCommitAsync(default!, default, Arg.Any<CancellationToken>());
        await deadLetters.Received(1).OnDeadLetteredAsync(
            Arg.Is<BackgroundJobContext>(job => job.JobId == JobId && job.AttemptCount == 3), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_DeferCannotBeWritten_RefiresCarryingTheDeferWithItsTime()
    {
        // Arrange — every try of the defer's write fails.
        var until = OutcomeNow.AddMinutes(15);
        var repository = ClaimingRepository(attempt: 1);
        repository.TryDeferAsync(new AttemptRef(JobId, 1), Arg.Any<JobDeferral>(), Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new TimeoutException("The database did not answer."));
        await using var provider = OutcomeServices(repository, new JobOutcome.Defer(until));
        var context = JobTriggerFiringOf(JobId);
        var stored = new List<ITrigger>();
        context.Scheduler.RescheduleJob(context.Trigger.Key, Arg.Do<ITrigger>(stored.Add), Arg.Any<CancellationToken>())
            .Returns(DateTimeOffset.UtcNow);

        // Act
        await ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider)
            .Execute(context, TestContext.Current.CancellationToken);

        // Assert — the re-fire writes the defer rather than re-claiming the row, which would spend the attempt.
        var carried = UnsavedOutcome.Read(stored.Should().ContainSingle().Subject.JobDataMap).Outcome;
        carried.Should().NotBeNull();
        carried!.Write.Should().Be(AttemptRowWrite.Deferred);
        carried.NextAttemptAt.Should().Be(until.UtcDateTime);
    }

    [Fact]
    public async Task Execute_FiringCarriesADefer_DefersAtItsTimeWithoutClaimingOrRunning()
    {
        // Arrange
        var until = OutcomeNow.AddMinutes(15).UtcDateTime;
        var observed = new ObservedRun();
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository.TryDeferAsync(new AttemptRef(JobId, 2), Arg.Any<JobDeferral>(), Arg.Any<CancellationToken>()).Returns(true);
        repository.BeginTransactionAsync(Arg.Any<CancellationToken>()).Returns(Substitute.For<IDbContextTransaction>());
        await using var provider = Services(repository, observed);
        var deferred = new UnsavedOutcome(2, AttemptRowWrite.Deferred, null, OutcomeNow.UtcDateTime, OutcomeNow.UtcDateTime)
        {
            NextAttemptAt = until,
        };
        var context = FiringCarrying(JobTriggerFiringOf(JobId), deferred);
        var wakeups = CaptureWakeups(provider, []);

        // Act
        await ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider)
            .Execute(context, TestContext.Current.CancellationToken);

        // Assert
        await repository.Received(1).TryDeferAsync(new AttemptRef(JobId, 2), new JobDeferral(until), CancellationToken.None);
        await repository.DidNotReceiveWithAnyArgs().TryClaimAsync(default!, Arg.Any<CancellationToken>());
        observed.ContextTenantId.Should().Be(-1);
        wakeups.Should().ContainSingle().Which.At.Should().Be(new DateTimeOffset(until));
    }

    // The probe returns the outcome; the clock reads the fixed now. MaxAttempts is the default 3.
    private static ServiceProvider OutcomeServices(
        IBackgroundJobStateRepository repository, JobOutcome outcome, IJobDeadLetterHandler? deadLetters = null)
    {
        var provider = Services(repository, new ObservedRun { Returns = outcome, DeadLetters = deadLetters });
        provider.GetRequiredService<IDateTimeProvider>().UtcNow.Returns(OutcomeNow);
        repository.BeginTransactionAsync(Arg.Any<CancellationToken>()).Returns(Substitute.For<IDbContextTransaction>());
        return provider;
    }
}
