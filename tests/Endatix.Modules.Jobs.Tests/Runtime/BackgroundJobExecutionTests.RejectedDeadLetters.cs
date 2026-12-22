using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.DependencyInjection;
using static Endatix.Modules.Jobs.Tests.Runtime.JobExecutionTestHost;

namespace Endatix.Modules.Jobs.Tests.Runtime;

/// <summary>
/// The dead-letter handler of a job whose carried outcome the database kept refusing while the scheduler kept refusing
/// the re-fire carrying it.
/// </summary>
public sealed partial class BackgroundJobExecutionTests
{
    [Fact]
    public async Task Execute_CarriedCompletionSpentWhileRefireRefused_CallsTheDeadLetterHandlerOnce()
    {
        // Arrange
        var repository = RejectingCompletions();
        repository.TryDeadLetterAsync(Arg.Any<UnfinishedRow>(), Arg.Any<AttemptFailure>(), Arg.Any<CancellationToken>())
            .Returns(true);
        repository.ReadJobAsync(ProbeJob, Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", MaxAttempts, null, JobStatus.DeadLettered, DeferCount: 0));
        var deadLetters = ObservedRun.DeadLetterHandler();
        await using var provider = OutcomeServices(repository, observed: new ObservedRun { DeadLetters = deadLetters });
        var context = FiringCarrying(JobTriggerFiringOf(JobId), Carried(AttemptRowWrite.Completed));
        RejectEveryTrigger(context.Scheduler);

        // Act
        await ExecuteWithinPatienceAsync(ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider), context);

        // Assert
        await repository.Received(1).TryDeadLetterAsync(
            new UnfinishedRow(ProbeJob, JobStatus.Processing, MaxAttempts), Arg.Any<AttemptFailure>(), Arg.Any<CancellationToken>());
        await deadLetters.Received(1).OnDeadLetteredAsync(
            Arg.Is<BackgroundJobContext>(job => job.JobId == JobId && job.AttemptCount == MaxAttempts), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_CarriedDeferSpentWhileRefireRefused_CallsTheDeadLetterHandlerOnceWithNoAttemptSpent()
    {
        // Arrange — a fresh job whose only attempt deferred; neither the defer nor its re-fire is ever taken.
        var repository = RejectingDefers();
        await using var provider = OutcomeServices(repository, observed: new ObservedRun { DeadLetters = ObservedRun.DeadLetterHandler() });
        var deadLetters = provider.GetRequiredService<ObservedRun>().DeadLetters!;
        var context = FiringCarrying(JobTriggerFiringOf(JobId), CarriedDeferOfFirstAttempt());
        RejectEveryTrigger(context.Scheduler);

        // Act
        await ExecuteWithinPatienceAsync(ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider), context);

        // Assert
        await repository.Received(1).TryDeadLetterAsync(
            new UnfinishedRow(ProbeJob, JobStatus.Processing, 1) { Deferred = true }, Arg.Any<AttemptFailure>(), Arg.Any<CancellationToken>());
        await deadLetters.Received(1).OnDeadLetteredAsync(
            Arg.Is<BackgroundJobContext>(job => job.JobId == JobId && job.AttemptCount == 0), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Execute_CarriedCompletionWrittenByTheRefusedFiring_CallsNoDeadLetterHandler()
    {
        // Arrange — the re-fire is refused, so the firing writes the outcome itself, and that write lands.
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository.TryCompleteAsync(new AttemptRef(ProbeJob, MaxAttempts), Arg.Any<JobFinish>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var deadLetters = ObservedRun.DeadLetterHandler();
        await using var provider = OutcomeServices(repository, observed: new ObservedRun { DeadLetters = deadLetters });
        var context = FiringCarrying(JobTriggerFiringOf(JobId), Carried(AttemptRowWrite.Completed));
        RejectEveryTrigger(context.Scheduler);

        // Act
        await ExecuteWithinPatienceAsync(ActivatorUtilities.CreateInstance<BackgroundJobExecution>(provider), context);

        // Assert
        await repository.DidNotReceiveWithAnyArgs().TryDeadLetterAsync(default!, default!, Arg.Any<CancellationToken>());
        await deadLetters.DidNotReceiveWithAnyArgs().OnDeadLetteredAsync(default!, Arg.Any<CancellationToken>());
    }

    private static UnsavedOutcome CarriedDeferOfFirstAttempt() =>
        new(1, AttemptRowWrite.Deferred, null, CarriedClaimedAt, CarriedEndedAt)
        {
            NextAttemptAt = _outcomeNow.AddMinutes(15).UtcDateTime,
        };

    // A defer write that throws on every try, as one breaking a constraint does, while the row still reads; the row read
    // after a dead-letter shows the defer count that write left.
    private static IBackgroundJobStateRepository RejectingDefers()
    {
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository.TryDeferAsync(new AttemptRef(ProbeJob, 1), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw new InvalidOperationException("The row breaks a constraint."));
        repository.ReadAttemptAsync(JobId, Arg.Any<CancellationToken>())
            .Returns(new JobAttemptState(JobStatus.Processing, 1));
        var deferCount = 0;
        repository.TryDeadLetterAsync(Arg.Any<UnfinishedRow>(), Arg.Any<AttemptFailure>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                deferCount = call.Arg<UnfinishedRow>().Deferred ? 1 : 0;
                return true;
            });
        repository.ReadJobAsync(ProbeJob, Arg.Any<CancellationToken>())
            .Returns(_ => new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", 1, null, JobStatus.DeadLettered, deferCount));
        return repository;
    }
}
