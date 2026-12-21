using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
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
}
