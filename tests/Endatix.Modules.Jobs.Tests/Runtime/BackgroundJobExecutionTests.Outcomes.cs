using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Endatix.Modules.Jobs.Tests.Runtime.JobExecutionTestHost;

namespace Endatix.Modules.Jobs.Tests.Runtime;

/// <summary>What the wrapper writes for each outcome a handler returns, and what it asks the wake-up for.</summary>
public sealed partial class BackgroundJobExecutionTests
{
    private static readonly DateTimeOffset _outcomeNow = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(7200, 7200)]
    [InlineData(6, 6)]
    [InlineData(2, 5)]
    [InlineData(0, 5)]
    [InlineData(-86400, 5)]
    public async Task Execute_HandlerAsksForRetryAtATime_RecordsTheRetryThenButNoSoonerThanFiveSeconds(
        int secondsFromNow, int dueSecondsFromNow)
    {
        // Arrange
        var due = _outcomeNow.AddSeconds(dueSecondsFromNow);
        var repository = LandingRepository();
        await using var provider = OutcomeServices(repository, new JobOutcome.Retry(_outcomeNow.AddSeconds(secondsFromNow)));
        var wakeups = CaptureWakeups(provider, []);

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert
        await ShouldHaveRecordedRetryAsync(repository, due);
        wakeups.Should().ContainSingle().Which.At.Should().Be(due);
    }

    // A throw is retried after the 30 s default backoff, which a first try of 40 s has already passed.
    public static TheoryData<bool, int> SlowFirstTries => new() { { false, 10 }, { true, 40 } };

    [Theory]
    [MemberData(nameof(SlowFirstTries))]
    public async Task Execute_RetryWriteLandsAfterTriesTookTime_KeepsTheRetryFiveSecondsAhead(bool threw, int firstTrySeconds)
    {
        // Arrange — the first try throws, and the clock has passed the retry's time when the second one lands.
        var landedAt = _outcomeNow.AddSeconds(firstTrySeconds);
        var due = landedAt.AddSeconds(5);
        var repository = LandingRepository();
        await using var provider = threw
            ? OutcomeServices(repository, observed: new ObservedRun { Throw = true })
            : OutcomeServices(repository, new JobOutcome.Retry(_outcomeNow));
        var clock = provider.GetRequiredService<IDateTimeProvider>();
        repository.RecordFailedAttemptAsync(new AttemptRef(ProbeJob, 1), Arg.Any<RetryableFailure>(), Arg.Any<CancellationToken>())
            .Returns(
                _ =>
                {
                    clock.UtcNow.Returns(landedAt);
                    throw new TimeoutException("The first try timed out.");
                },
                _ => true);
        var wakeups = CaptureWakeups(provider, []);

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert
        await repository.Received(1).RecordFailedAttemptAsync(
            new AttemptRef(ProbeJob, 1),
            Arg.Is<RetryableFailure>(failure => failure.NextAttemptAt == due.UtcDateTime),
            CancellationToken.None);
        wakeups.Should().ContainSingle().Which.At.Should().Be(due);
    }

    // A backoff base of 1 s, or a first retry delay of 1 s.
    [Theory]
    [InlineData(1, null)]
    [InlineData(null, 1)]
    public async Task Execute_ThrowWithAWaitUnderFiveSeconds_RecordsTheRetryFiveSecondsAhead(
        int? backoffBaseSeconds, int? firstRetryDelaySeconds)
    {
        // Arrange
        var options = new BackgroundJobsOptions { BackoffBaseSeconds = backoffBaseSeconds };
        if (firstRetryDelaySeconds is { } firstDelay)
        {
            options.JobTypes[ProbeJobType] = new() { RetryDelaysSeconds = [firstDelay, 600] };
        }

        var due = _outcomeNow.AddSeconds(5);
        var repository = LandingRepository();
        await using var provider = Services(repository, new ObservedRun { Throw = true }, options);
        provider.GetRequiredService<IDateTimeProvider>().UtcNow.Returns(_outcomeNow);
        repository.BeginTransactionAsync(Arg.Any<CancellationToken>()).Returns(Substitute.For<IDbContextTransaction>());
        var wakeups = CaptureWakeups(provider, []);

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert
        await repository.Received(1).RecordFailedAttemptAsync(
            new AttemptRef(ProbeJob, 1),
            Arg.Is<RetryableFailure>(failure => failure.NextAttemptAt == due.UtcDateTime),
            CancellationToken.None);
        wakeups.Should().ContainSingle().Which.At.Should().Be(due);
    }

    [Theory]
    [InlineData(7200, 7200)]
    [InlineData(null, 600)]
    public async Task Execute_HandlerAsksForRetryOfATypeWithRetryDelays_RecordsItsTimeElseTheFirstDelay(
        int? retryInSeconds, int dueSecondsFromNow)
    {
        // Arrange
        var due = _outcomeNow.AddSeconds(dueSecondsFromNow);
        var repository = LandingRepository();
        var options = new BackgroundJobsOptions { JobTypes = { [ProbeJobType] = new() { RetryDelaysSeconds = [600, 1200] } } };
        var retry = new JobOutcome.Retry(retryInSeconds is { } seconds ? _outcomeNow.AddSeconds(seconds) : null);
        await using var provider = Services(repository, new ObservedRun { Returns = retry }, options);
        provider.GetRequiredService<IDateTimeProvider>().UtcNow.Returns(_outcomeNow);
        repository.BeginTransactionAsync(Arg.Any<CancellationToken>()).Returns(Substitute.For<IDbContextTransaction>());
        var wakeups = CaptureWakeups(provider, []);

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert
        await ShouldHaveRecordedRetryAsync(repository, due);
        wakeups.Should().ContainSingle().Which.At.Should().Be(due);
    }

    [Fact]
    public async Task Execute_HandlerAsksForRetryWithNoTime_RecordsTheRetryAfterTheBackoff()
    {
        // Arrange — the default backoff base, 30 s, on the first attempt.
        var due = _outcomeNow.AddSeconds(30);
        var repository = LandingRepository();
        await using var provider = OutcomeServices(repository, new JobOutcome.Retry());
        var wakeups = CaptureWakeups(provider, []);

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert
        await ShouldHaveRecordedRetryAsync(repository, due);
        wakeups.Should().ContainSingle().Which.At.Should().Be(due);
    }

    [Fact]
    public async Task Execute_HandlerReturnsNoOutcome_RecordsARetryAsForAThrow()
    {
        // Arrange
        var repository = LandingRepository();
        await using var provider = Services(repository, new ObservedRun { ReturnNoOutcome = true });
        provider.GetRequiredService<IDateTimeProvider>().UtcNow.Returns(_outcomeNow);
        repository.BeginTransactionAsync(Arg.Any<CancellationToken>()).Returns(Substitute.For<IDbContextTransaction>());

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert
        await repository.Received(1).RecordFailedAttemptAsync(
            new AttemptRef(ProbeJob, 1),
            Arg.Is<RetryableFailure>(failure => failure.Failure.ErrorMessage == BackgroundJobMessages.HandlerThrew),
            CancellationToken.None);
    }

    [Fact]
    public async Task Execute_HandlerAsksForRetryWithAttemptsSpent_DeadLettersWithoutMovingTheWakeup()
    {
        // Arrange — the last of the default three attempts.
        var repository = LandingRepository(attempt: 3);
        await using var provider = OutcomeServices(repository, new JobOutcome.Retry(_outcomeNow.AddHours(1)));

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert — the job will not run again, so its wake-up is not moved.
        await repository.Received(1).RecordFailedAttemptAsync(
            new AttemptRef(ProbeJob, 3),
            Arg.Is<RetryableFailure>(failure => failure.MaxAttempts == 3
                && failure.Failure.ErrorMessage == BackgroundJobMessages.RETRY_REQUESTED_ON_LAST_ATTEMPT),
            CancellationToken.None);
        await provider.GetRequiredService<IJobWakeup>().DidNotReceiveWithAnyArgs()
            .RescheduleAndCommitAsync(default!, default, Arg.Any<CancellationToken>());
        provider.GetRequiredService<IJobMetrics>().Received(1).Record(JobLifecycleEvent.DeadLettered, ProbeJobType);
    }

    [Fact]
    public async Task Execute_RetryWriteMatchesNoRow_SchedulesNothingAndDoesNotRefire()
    {
        // Arrange — the row moved on from this attempt, cancelled or taken over, while the handler ran.
        var repository = LandingRepository();
        repository.RecordFailedAttemptAsync(new AttemptRef(ProbeJob, 1), Arg.Any<RetryableFailure>(), Arg.Any<CancellationToken>())
            .Returns(false);
        await using var provider = OutcomeServices(repository, new JobOutcome.Retry());
        var context = JobTriggerFiringOf(JobId);

        // Act
        await RunAsync(provider, context);

        // Assert — the row is left to whoever moved it on: its wake-up is not moved, and the job is not fired again.
        await provider.GetRequiredService<IJobWakeup>().DidNotReceiveWithAnyArgs()
            .RescheduleAndCommitAsync(default!, default, Arg.Any<CancellationToken>());
        await context.Scheduler.DidNotReceiveWithAnyArgs().RescheduleJob(default!, default!, Arg.Any<CancellationToken>());
        await context.Scheduler.DidNotReceive()
            .ScheduleJob(Arg.Any<Quartz.ITrigger>(), Arg.Any<Quartz.ScheduleJobOptions>(), Arg.Any<CancellationToken>());
        provider.GetRequiredService<IJobMetrics>().DidNotReceive().Record(JobLifecycleEvent.RetryScheduled, ProbeJobType);
    }

    // A row the firing claims at attempt, on which a retry or a defer write lands.
    private static IBackgroundJobStateRepository LandingRepository(int attempt = 1, int deferCount = 0)
    {
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository.TryClaimAsync(ClaimOfJob(recovering: false), Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", attempt, null, JobStatus.Processing, deferCount));
        repository.RecordFailedAttemptAsync(new AttemptRef(ProbeJob, attempt), Arg.Any<RetryableFailure>(), Arg.Any<CancellationToken>())
            .Returns(true);
        repository.TryDeferAsync(new AttemptRef(ProbeJob, attempt), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(true);
        return repository;
    }

    private static Task ShouldHaveRecordedRetryAsync(IBackgroundJobStateRepository repository, DateTimeOffset due) =>
        repository.Received(1).RecordFailedAttemptAsync(
            new AttemptRef(ProbeJob, 1),
            Arg.Is<RetryableFailure>(failure => failure.NextAttemptAt == due.UtcDateTime
                && failure.Failure.ErrorMessage == BackgroundJobMessages.RETRY_REQUESTED),
            CancellationToken.None);

    private static async Task RunAsync(IServiceProvider provider, Quartz.IJobExecutionContext context) =>
        await ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider)
            .Execute(context, TestContext.Current.CancellationToken);

    // The probe returns the outcome; the clock reads the fixed now. MaxAttempts is the default 3.
    private static ServiceProvider OutcomeServices(
        IBackgroundJobStateRepository repository, JobOutcome? outcome = null, ObservedRun? observed = null)
    {
        var provider = Services(repository, observed ?? new ObservedRun { Returns = outcome });
        provider.GetRequiredService<IDateTimeProvider>().UtcNow.Returns(_outcomeNow);
        repository.BeginTransactionAsync(Arg.Any<CancellationToken>()).Returns(Substitute.For<IDbContextTransaction>());
        return provider;
    }

    [Fact]
    public async Task Execute_HandlerAsksForRetryWithAttemptsSpent_DeadLettersAndCallsTheDeadLetterHandler()
    {
        // Arrange — the last attempt; the job had deferred once, which does not count.
        var repository = LandingRepository(attempt: 4, deferCount: 1);
        repository.ReadJobAsync(ProbeJob, Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", 4, null, JobStatus.DeadLettered, DeferCount: 1));
        var deadLetters = ObservedRun.DeadLetterHandler();
        await using var provider = OutcomeServices(
            repository, observed: new ObservedRun { Returns = new JobOutcome.Retry(), DeadLetters = deadLetters });

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert — three attempts spent of three; the wake-up is not moved for a job that will not run again.
        await provider.GetRequiredService<IJobWakeup>().DidNotReceiveWithAnyArgs()
            .RescheduleAndCommitAsync(default!, default, Arg.Any<CancellationToken>());
        await deadLetters.Received(1).OnDeadLetteredAsync(
            Arg.Is<BackgroundJobContext>(job => job.JobId == JobId && job.AttemptCount == 3), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_LastAttemptDeadLetters_CountsTheDeadLetterBeforeCallingTheHandler()
    {
        // Arrange
        var repository = LandingRepository(attempt: MaxAttempts);
        repository.ReadJobAsync(ProbeJob, Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", MaxAttempts, null, JobStatus.DeadLettered, DeferCount: 0));
        var deadLetters = ObservedRun.DeadLetterHandler();
        await using var provider = OutcomeServices(
            repository, observed: new ObservedRun { Returns = new JobOutcome.Retry(), DeadLetters = deadLetters });
        var metrics = provider.GetRequiredService<IJobMetrics>();
        var countedBeforeTheCall = false;
        deadLetters.OnDeadLetteredAsync(default!, TestContext.Current.CancellationToken).ReturnsForAnyArgs(_ =>
        {
            countedBeforeTheCall = metrics.ReceivedCalls().Any(call =>
                call.GetMethodInfo().Name == nameof(IJobMetrics.Record)
                && call.GetArguments()[0] is JobLifecycleEvent.DeadLettered);
            return Task.CompletedTask;
        });

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert
        await deadLetters.ReceivedWithAnyArgs(1).OnDeadLetteredAsync(default!, Arg.Any<CancellationToken>());
        countedBeforeTheCall.Should().BeTrue();
    }

    [Fact]
    public async Task Execute_HandlerAsksForRetryWithAttemptsLeft_CallsNoDeadLetterHandler()
    {
        // Arrange
        var repository = LandingRepository();
        var deadLetters = ObservedRun.DeadLetterHandler();
        await using var provider = OutcomeServices(
            repository, observed: new ObservedRun { Returns = new JobOutcome.Retry(), DeadLetters = deadLetters });

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert
        await deadLetters.DidNotReceiveWithAnyArgs().OnDeadLetteredAsync(default!, Arg.Any<CancellationToken>());
        await repository.DidNotReceiveWithAnyArgs().ReadJobAsync(default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_LastAttemptsDeadLetterFindsTheRowMovedOn_CallsNoDeadLetterHandler()
    {
        // Arrange — another attempt took the row over before this one's dead-letter landed.
        var repository = LandingRepository(attempt: MaxAttempts);
        repository.RecordFailedAttemptAsync(new AttemptRef(ProbeJob, MaxAttempts), Arg.Any<RetryableFailure>(), Arg.Any<CancellationToken>())
            .Returns(false);
        repository.ReadJobAsync(ProbeJob, Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", MaxAttempts + 1, null, JobStatus.Processing, DeferCount: 0));
        var deadLetters = ObservedRun.DeadLetterHandler();
        await using var provider = OutcomeServices(
            repository, observed: new ObservedRun { Returns = new JobOutcome.Retry(), DeadLetters = deadLetters });

        // Act
        await RunAsync(provider, JobTriggerFiringOf(JobId));

        // Assert
        await deadLetters.DidNotReceiveWithAnyArgs().OnDeadLetteredAsync(default!, Arg.Any<CancellationToken>());
    }
}
