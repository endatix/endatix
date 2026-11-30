using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class BackgroundJobStateRepositoryIntegrationTests
{
    [Theory]
    [InlineData(JobStatus.Pending)]
    [InlineData(JobStatus.Retrying)]
    [InlineData(JobStatus.Processing)]
    public async Task TryClaimAsync_DifferentType_PreservesRow(JobStatus status)
    {
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Factory.Services.CreateScope();
        var context = JobsContext(scope);
        var id = await SeedAsync(context, token, status: status, attemptCount: 2);
        var before = await ReadAsync(context, id, token);
        var repository = new BackgroundJobStateRepository(context);
        var claim = new JobClaim(new(id, "Other"), Now, KnownMaxAttempts, Recovering: status == JobStatus.Processing);

        (await repository.TryClaimAsync(claim, token)).Should().BeNull();

        (await ReadAsync(context, id, token)).Should().BeEquivalentTo(before);
    }

    [Theory]
    [InlineData("Other")]
    [InlineData("known")]
    [InlineData("Known ")]
    public async Task OutcomeWrites_DifferentType_LeaveProcessingAttemptUnchanged(string expectedType)
    {
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Factory.Services.CreateScope();
        var context = JobsContext(scope);
        var id = await SeedAsync(context, token, status: JobStatus.Processing, attemptCount: 3);
        var before = await ReadAsync(context, id, token);
        var repository = new BackgroundJobStateRepository(context);
        var attempt = new AttemptRef(new(id, expectedType), 3);
        var failure = FailureAt(FailureMessage);
        var seen = new UnfinishedRow(attempt.Job, before.Status, before.AttemptCount);

        (await repository.TryCompleteAsync(attempt, FinishedNow, token)).Should().BeFalse();
        (await repository.TryFailAsync(attempt, failure, token)).Should().BeFalse();
        (await repository.RecordFailedAttemptAsync(attempt, Retryable(failure), token)).Should().BeFalse();
        (await repository.TryDeadLetterSpentAsync(attempt, failure, token)).Should().BeFalse();
        (await repository.TryDeadLetterAsync(seen, failure, token)).Should().BeFalse();

        (await ReadAsync(context, id, token)).Should().BeEquivalentTo(before);
    }
}
