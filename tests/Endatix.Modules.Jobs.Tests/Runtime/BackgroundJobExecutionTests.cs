using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Jobs.Runtime;
using Endatix.Modules.Jobs.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Quartz;
using static Endatix.Modules.Jobs.Tests.Runtime.JobExecutionTestHost;

namespace Endatix.Modules.Jobs.Tests.Runtime;

public sealed partial class BackgroundJobExecutionTests
{
    private const int MaxAttempts = 3;

    // Attempt 4 of 3 is a throw past the budget after a recovery took an attempt of its own.
    public static TheoryData<string, int, string> Outcomes => new()
    {
        { nameof(AttemptEnd.Succeeded), 1, nameof(AttemptRowWrite.Completed) },
        { nameof(AttemptEnd.ReturnedFailure), 1, nameof(AttemptRowWrite.Failed) },
        { nameof(AttemptEnd.Threw), 2, nameof(AttemptRowWrite.Retrying) },
        { nameof(AttemptEnd.Threw), 3, nameof(AttemptRowWrite.DeadLettered) },
        { nameof(AttemptEnd.Threw), 4, nameof(AttemptRowWrite.DeadLettered) },
        { nameof(AttemptEnd.RetryRequested), 3, nameof(AttemptRowWrite.DeadLettered) },
        { nameof(AttemptEnd.Deferred), 1, nameof(AttemptRowWrite.Deferred) },
        { nameof(AttemptEnd.Deferred), 3, nameof(AttemptRowWrite.Deferred) },
        { nameof(AttemptEnd.Canceled), 1, nameof(AttemptRowWrite.None) },
        { nameof(AttemptEnd.HostShutdown), 1, nameof(AttemptRowWrite.None) },
        { nameof(AttemptEnd.Superseded), 1, nameof(AttemptRowWrite.None) },
    };

    [Theory]
    [MemberData(nameof(Outcomes))]
    public void DecideOutcome_EachHandlerOutcome_ReturnsExpectedRowWrite(
        string endName,
        int attemptCount,
        string expectedRowName)
    {
        // Arrange
        var end = Enum.Parse<AttemptEnd>(endName);
        var expectedRow = Enum.Parse<AttemptRowWrite>(expectedRowName);

        // Act
        var write = AttemptDecision.Decide(end, attemptCount, MaxAttempts);

        // Assert
        write.Should().Be(expectedRow);
    }

    [Fact]
    public async Task ResolveContext_ClaimedRow_UsesRowTenantAndLeavesAmbientUnset()
    {
        // Arrange — the host serves no tenant, and the claimed row belongs to tenant A.
        var observed = new ObservedRun();
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository
            .TryClaimAsync(ClaimOfJob(recovering: false), Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", 1, null, JobStatus.Processing, DeferCount: 0));
        repository.TryCompleteAsync(new AttemptRef(ProbeJob, 1), Arg.Any<JobFinish>(), Arg.Any<CancellationToken>()).Returns(true);
        await using var provider = Services(repository, observed);
        var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider);

        // Act
        await execution.Execute(FiringOf(JobId), TestContext.Current.CancellationToken);

        // Assert — the handler scopes its queries by the context's tenant, and nothing made tenant A ambient.
        observed.ContextTenantId.Should().Be(TenantA);
        observed.AmbientTenantId.Should().Be(0);
        await repository.Received(1).TryCompleteAsync(
            new AttemptRef(ProbeJob, 1), Arg.Is<JobFinish>(finish => finish.Retention == TimeSpan.FromDays(7)), CancellationToken.None);
    }

    [Fact]
    public async Task Execute_RecoveredOnLastAttempt_DeadLettersWithoutRunningHandler()
    {
        // Arrange — the node running the job's last attempt stopped, and another node recovers it.
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository
            .TryDeadLetterSpentAsync(
                new AttemptRef(ProbeJob, 3),
                Arg.Is<AttemptFailure>(failure => failure.ErrorMessage == BackgroundJobMessages.StoppedOnLastAttempt),
                Arg.Any<CancellationToken>())
            .Returns(true);
        repository.ReadJobAsync(ProbeJob, Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", 3, null, JobStatus.DeadLettered, DeferCount: 0));
        var deadLetters = ObservedRun.DeadLetterHandler();
        await using var provider = Services(repository, new ObservedRun { DeadLetters = deadLetters });
        var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider);

        // Act
        await execution.Execute(RecoveryOf(JobId), TestContext.Current.CancellationToken);

        // Assert — the handler is not run, and the job type's dead-letter handler is told, with the last attempt.
        provider.GetRequiredService<ObservedRun>().ContextTenantId.Should().Be(-1);
        await repository.DidNotReceiveWithAnyArgs().TryClaimAsync(default!, Arg.Any<CancellationToken>());
        await deadLetters.Received(1).OnDeadLetteredAsync(
            Arg.Is<BackgroundJobContext>(job => job.JobId == JobId && job.TenantId == TenantA && job.AttemptCount == 3),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_RecoveredWithAttemptsLeft_ReclaimsAndRuns()
    {
        // Arrange
        var deadLetters = ObservedRun.DeadLetterHandler();
        var observed = new ObservedRun { DeadLetters = deadLetters };
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository
            .TryDeadLetterSpentAsync(
                Arg.Is<AttemptRef>(attempt => attempt.JobId == JobId), Arg.Any<AttemptFailure>(), Arg.Any<CancellationToken>())
            .Returns(false);
        repository
            .TryClaimAsync(ClaimOfJob(recovering: true), Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", 2, null, JobStatus.Processing, DeferCount: 0));
        repository.TryCompleteAsync(new AttemptRef(ProbeJob, 2), Arg.Any<JobFinish>(), Arg.Any<CancellationToken>()).Returns(true);
        await using var provider = Services(repository, observed);
        var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider);

        // Act
        await execution.Execute(RecoveryOf(JobId), TestContext.Current.CancellationToken);

        // Assert
        observed.ContextTenantId.Should().Be(TenantA);
        await repository.Received(1).TryClaimAsync(
            Arg.Is<JobClaim>(claim => claim.Recovering && claim.MaxAttempts == MaxAttempts), Arg.Any<CancellationToken>());
        await repository.Received(1).TryCompleteAsync(new AttemptRef(ProbeJob, 2), Arg.Any<JobFinish>(), CancellationToken.None);
        await repository.DidNotReceiveWithAnyArgs().ReadJobAsync(default!, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_HandlerSucceedsAsShutdownStarts_RecordsCompletion()
    {
        // Arrange — the host stops waiting just as the handler finishes its work.
        var observed = new ObservedRun { RaiseShutdown = true };
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository
            .TryClaimAsync(ClaimOfJob(recovering: false), Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", 1, null, JobStatus.Processing, DeferCount: 0));
        repository.TryCompleteAsync(new AttemptRef(ProbeJob, 1), Arg.Any<JobFinish>(), Arg.Any<CancellationToken>()).Returns(true);
        await using var provider = Services(repository, observed);
        var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider);

        // Act
        await execution.Execute(FiringOf(JobId), TestContext.Current.CancellationToken);

        // Assert — recorded, so recovery does not run the finished work again.
        provider.GetRequiredService<JobsShutdownSignal>().IsRaised.Should().BeTrue();
        await repository.Received(1).TryCompleteAsync(
            new AttemptRef(ProbeJob, 1), Arg.Is<JobFinish>(finish => finish.Retention == TimeSpan.FromDays(7)), CancellationToken.None);
    }

    [Fact]
    public async Task Execute_HandlerStoppedByShutdown_RecordsAbandonedAndWritesNothing()
    {
        // Arrange
        var observed = new ObservedRun { RaiseShutdown = true, ThrowAfterShutdown = true };
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository
            .TryClaimAsync(ClaimOfJob(recovering: false), Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", 1, null, JobStatus.Processing, DeferCount: 0));
        await using var provider = Services(repository, observed);
        var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider);

        // Act
        await execution.Execute(FiringOf(JobId), TestContext.Current.CancellationToken);

        // Assert
        var metrics = provider.GetRequiredService<IJobMetrics>();
        metrics.Received(1).Record(JobLifecycleEvent.Abandoned, ProbeJobType);
        metrics.Received(1).ObserveDuration(ProbeJobType, Arg.Any<TimeSpan>(), JobAttemptOutcome.Abandoned);
        await repository.DidNotReceiveWithAnyArgs().RecordFailedAttemptAsync(default, default, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_HandlerAsksForRetryOrDefersAsShutdownStarts_RecordsAbandonedAndWritesNothing(bool defers)
    {
        // Arrange — a retry or a defer returned during a shutdown may be the handler's answer to being cancelled.
        JobOutcome returned = defers ? new JobOutcome.Defer(DateTimeOffset.UtcNow.AddMinutes(15)) : new JobOutcome.Retry();
        var observed = new ObservedRun { RaiseShutdown = true, Returns = returned };
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository
            .TryClaimAsync(ClaimOfJob(recovering: false), Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", 1, null, JobStatus.Processing, DeferCount: 0));
        await using var provider = Services(repository, observed);
        var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider);

        // Act
        await execution.Execute(FiringOf(JobId), TestContext.Current.CancellationToken);

        // Assert
        provider.GetRequiredService<IJobMetrics>().Received(1).Record(JobLifecycleEvent.Abandoned, ProbeJobType);
        await repository.DidNotReceiveWithAnyArgs().RecordFailedAttemptAsync(default, default, Arg.Any<CancellationToken>());
        await repository.DidNotReceiveWithAnyArgs().TryDeferAsync(default, default, Arg.Any<CancellationToken>());
        await provider.GetRequiredService<IJobWakeup>().DidNotReceiveWithAnyArgs()
            .RescheduleAndCommitAsync(default!, default, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_RecoveredRunThrowsWithAttemptsLeft_RecordsRetryThenWakesItsOwnTrigger()
    {
        // Arrange — a recovery firing has its own trigger key, so the next attempt wakes the job's own trigger.
        var observed = new ObservedRun { Throw = true };
        var steps = new List<string>();
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository
            .TryClaimAsync(ClaimOfJob(recovering: true), Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", 2, null, JobStatus.Processing, DeferCount: 0));
        repository
            .RecordFailedAttemptAsync(
                new AttemptRef(ProbeJob, 2),
                Arg.Is<RetryableFailure>(failure => failure.MaxAttempts == 3),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                steps.Add("record retrying");
                return true;
            });
        await using var provider = Services(repository, observed);
        var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider);
        var wakeups = CaptureWakeups(provider, steps);

        // Act
        await execution.Execute(RecoveryOf(JobId), TestContext.Current.CancellationToken);

        // Assert
        steps.Should().Equal("record retrying", "schedule wake-up");
        wakeups.Should().ContainSingle().Which.Should().Match<JobWakeup>(
            wakeup => wakeup.JobId == JobId && wakeup.JobType == ProbeJobType);
    }

    [Fact]
    public async Task Execute_ThrowsWithAttemptsLeft_RecordsRetryThenWakesTheJobAtItsNextAttempt()
    {
        // Arrange
        var now = new DateTimeOffset(2026, 10, 5, 12, 0, 0, TimeSpan.Zero);
        var steps = new List<string>();
        var repository = RetryRecordingRepository(steps);
        await using var provider = Services(repository, new ObservedRun { Throw = true });
        provider.GetRequiredService<IDateTimeProvider>().UtcNow.Returns(now);
        var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider);
        var wakeups = CaptureWakeups(provider, steps);

        // Act
        await execution.Execute(JobTriggerFiringOf(JobId), TestContext.Current.CancellationToken);

        // Assert — the row says when the next attempt is due, and the wake-up is moved to that time after it.
        steps.Should().Equal("record retrying", "schedule wake-up");
        wakeups.Should().ContainSingle().Which.At.Should().Be(now.AddSeconds(30));
        await repository.Received(1).RecordFailedAttemptAsync(
            new AttemptRef(ProbeJob, 1),
            Arg.Is<RetryableFailure>(failure => failure.NextAttemptAt == now.AddSeconds(30).UtcDateTime),
            CancellationToken.None);
    }

    [Fact]
    public async Task Execute_LegacyTriggerWithRetryPolicyThrowsWithAttemptsLeft_ReturnsAndWakesTheJobForItsRetry()
    {
        // Arrange — the trigger was stored by an earlier version, with a scheduler retry policy.
        var steps = new List<string>();
        var repository = RetryRecordingRepository(steps);
        await using var provider = Services(repository, new ObservedRun { Throw = true });
        var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider);
        var context = LegacyJobTriggerFiringOf(JobId);
        CaptureWakeups(provider, steps);

        // Act
        var act = async () => await execution.Execute(context, TestContext.Current.CancellationToken);

        // Assert — returning leaves the scheduler's policy nothing to retry; the wake-up runs the retry once.
        await act.Should().NotThrowAsync();
        steps.Should().Equal("record retrying", "schedule wake-up");
    }

    private static IBackgroundJobStateRepository RetryRecordingRepository(List<string> steps)
    {
        var repository = ClaimingRepository(attempt: 1);
        repository
            .RecordFailedAttemptAsync(new AttemptRef(ProbeJob, 1), Arg.Any<RetryableFailure>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                steps.Add("record retrying");
                return true;
            });
        return repository;
    }

    private static List<JobWakeup> CaptureWakeups(IServiceProvider provider, List<string> steps)
    {
        var wakeups = new List<JobWakeup>();
        provider.GetRequiredService<IJobWakeup>()
            .RescheduleAndCommitAsync(
                Arg.Any<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction>(),
                Arg.Any<JobWakeup>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                wakeups.Add(call.Arg<JobWakeup>());
                steps.Add("schedule wake-up");
                return Task.CompletedTask;
            });
        return wakeups;
    }

    [Fact]
    public async Task Execute_OutcomeWriteFailsOnce_TriesAgainAndRecordsCompletion()
    {
        // Arrange
        var repository = ClaimingRepository(attempt: 1);
        repository.TryCompleteAsync(new AttemptRef(ProbeJob, 1), Arg.Any<JobFinish>(), Arg.Any<CancellationToken>())
            .Returns(_ => throw new TimeoutException("The database did not answer."), _ => Task.FromResult(true));
        await using var provider = Services(repository, new ObservedRun());
        var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider);
        var context = JobTriggerFiringOf(JobId);

        // Act
        await execution.Execute(context, TestContext.Current.CancellationToken);

        // Assert
        await repository.Received(2).TryCompleteAsync(new AttemptRef(ProbeJob, 1), Arg.Any<JobFinish>(), CancellationToken.None);
        provider.GetRequiredService<IJobMetrics>().Received(1).Record(JobLifecycleEvent.Completed, ProbeJobType);
        context.Scheduler.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Execute_OutcomeWriteKeepsFailing_ReschedulesItsTriggerToReclaimTheRow()
    {
        // Arrange
        var repository = ClaimingRepository(attempt: 1);
        repository.TryCompleteAsync(new AttemptRef(ProbeJob, 1), Arg.Any<JobFinish>(), Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new TimeoutException("The database did not answer."));
        await using var provider = Services(repository, new ObservedRun());
        var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider);
        var context = JobTriggerFiringOf(JobId);
        ITrigger? rescheduled = null;
        context.Scheduler
            .RescheduleJob(context.Trigger.Key, Arg.Do<ITrigger>(trigger => rescheduled = trigger), Arg.Any<CancellationToken>())
            .Returns(DateTimeOffset.UtcNow);

        // Act
        await execution.Execute(context, TestContext.Current.CancellationToken);

        // Assert — the firing trigger itself fires again, marked to take over the row this attempt left Processing.
        await repository.Received(OutcomeWriteRetries.Default.Tries)
            .TryCompleteAsync(new AttemptRef(ProbeJob, 1), Arg.Any<JobFinish>(), CancellationToken.None);
        rescheduled.Should().NotBeNull();
        rescheduled.Key.Should().Be(context.Trigger.Key);
        rescheduled.JobDataMap.GetString(BackgroundJobExecution.ReclaimKey).Should().Be(bool.TrueString);
        provider.GetRequiredService<IJobMetrics>().DidNotReceive().Record(JobLifecycleEvent.Completed, Arg.Any<string>());
    }

    [Fact]
    public async Task Execute_OutcomeWriteFailsDuringShutdown_LeavesTheFiringForRecovery()
    {
        // Arrange — the host stops as the handler succeeds, and the write that follows fails.
        var repository = ClaimingRepository(attempt: 1);
        repository.TryCompleteAsync(new AttemptRef(ProbeJob, 1), Arg.Any<JobFinish>(), Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new TimeoutException("The database did not answer."));
        await using var provider = Services(repository, new ObservedRun { RaiseShutdown = true });
        var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider);
        var context = JobTriggerFiringOf(JobId);

        // Act
        await execution.Execute(context, TestContext.Current.CancellationToken);

        // Assert — no further tries and no rescheduling on a scheduler that has stopped.
        await repository.Received(1).TryCompleteAsync(
            new AttemptRef(ProbeJob, 1), Arg.Is<JobFinish>(finish => finish.Retention == TimeSpan.FromDays(7)), CancellationToken.None);
        context.Scheduler.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Execute_ReclaimingFiring_ReclaimsTheRowLeftProcessing()
    {
        // Arrange
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository
            .TryClaimAsync(ClaimOfJob(recovering: true), Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", 2, null, JobStatus.Processing, DeferCount: 0));
        repository.TryCompleteAsync(new AttemptRef(ProbeJob, 2), Arg.Any<JobFinish>(), Arg.Any<CancellationToken>()).Returns(true);
        await using var provider = Services(repository, new ObservedRun());
        var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider);
        var context = JobTriggerFiringOf(JobId);
        context.MergedJobDataMap.Returns(new JobDataMap
        {
            [BackgroundJobExecution.JobIdKey] = JobId.ToString(),
            [BackgroundJobExecution.ReclaimKey] = bool.TrueString,
        });

        // Act
        await execution.Execute(context, TestContext.Current.CancellationToken);

        // Assert
        await repository.Received(1)
            .TryClaimAsync(ClaimOfJob(recovering: true), Arg.Any<CancellationToken>());
        await repository.Received(1).TryCompleteAsync(new AttemptRef(ProbeJob, 2), Arg.Any<JobFinish>(), CancellationToken.None);
    }

    [Fact]
    public async Task Execute_AttemptTakenOverWhileRunning_StopsHandlerAndRecordsAbandoned()
    {
        // Arrange — while the handler runs, the row moves on to an attempt another node took over.
        var observed = new ObservedRun { WaitForCancellation = true };
        var repository = ClaimingRepository(attempt: 1);
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobAttemptState(JobStatus.Processing, 2));
        await using var provider = Services(repository, observed, new BackgroundJobsOptions { CancellationPollSeconds = 1 });
        var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider);

        // Act
        await execution.Execute(JobTriggerFiringOf(JobId), TestContext.Current.CancellationToken);

        // Assert
        observed.HandlerTokenCancelled.Should().BeTrue();
        await repository.DidNotReceiveWithAnyArgs().TryCompleteAsync(default, default, Arg.Any<CancellationToken>());
        await repository.DidNotReceiveWithAnyArgs()
            .RecordFailedAttemptAsync(default, default, Arg.Any<CancellationToken>());
        var metrics = provider.GetRequiredService<IJobMetrics>();
        metrics.Received(1).Record(JobLifecycleEvent.Abandoned, ProbeJobType);
        metrics.Received(1).ObserveDuration(ProbeJobType, Arg.Any<TimeSpan>(), JobAttemptOutcome.Abandoned);
    }

    [Fact]
    public void Resolve_ClaimedRow_CopiesRowFields()
    {
        // Arrange
        var resolver = new JobRowExecutionContextResolver();
        var claimed = new ClaimedJob(JobId, ProbeJobType, TenantA, """{"a":1}""", 3, "trace", JobStatus.Processing, DeferCount: 0);

        // Act
        var context = resolver.Resolve(claimed);

        // Assert
        context.Should().Be(new BackgroundJobContext(JobId, ProbeJobType, TenantA, """{"a":1}""", 3));
    }
}
