using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Endatix.IntegrationTests;

public sealed partial class BackgroundJobStateRepositoryIntegrationTests
{
    [Theory]
    [InlineData(JobStatus.Pending, "Other")]
    [InlineData(JobStatus.Pending, "known")]
    [InlineData(JobStatus.Pending, "Known ")]
    [InlineData(JobStatus.Retrying, "Other")]
    [InlineData(JobStatus.Retrying, "known")]
    [InlineData(JobStatus.Retrying, "Known ")]
    [InlineData(JobStatus.Processing, "Other")]
    [InlineData(JobStatus.Processing, "known")]
    [InlineData(JobStatus.Processing, "Known ")]
    public async Task TryClaimAsync_DifferentType_PreservesRow(JobStatus status, string expectedType)
    {
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Factory.Services.CreateScope();
        var context = JobsContext(scope);
        var id = await SeedAsync(context, token, status: status, attemptCount: 2);
        var before = await ReadAsync(context, id, token);
        var repository = RepositoryOf(context);
        var claim = new JobClaim(new(id, expectedType), Now, KnownMaxAttempts, Recovering: status == JobStatus.Processing);

        (await repository.TryClaimAsync(claim, token)).Should().BeNull();

        (await ReadAsync(context, id, token)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task TryClaimAsync_DifferentType_LogsWarning()
    {
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Factory.Services.CreateScope();
        var context = JobsContext(scope);
        var id = await SeedAsync(context, token, status: JobStatus.Pending, attemptCount: 0);
        var logger = Substitute.For<ILogger<BackgroundJobStateRepository>>();
        var repository = RepositoryOf(context, logger);

        await repository.TryClaimAsync(new JobClaim(new(id, "Other"), Now, KnownMaxAttempts), token);

        logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => (LogLevel)call.GetArguments()[0]!)
            .Should().Equal(LogLevel.Warning);
    }

    [Fact]
    public async Task TryClaimAsync_MissingJob_LogsNothing()
    {
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Factory.Services.CreateScope();
        var logger = Substitute.For<ILogger<BackgroundJobStateRepository>>();
        var repository = RepositoryOf(JobsContext(scope), logger);

        await repository.TryClaimAsync(new JobClaim(new(long.MaxValue, KnownJobType), Now, KnownMaxAttempts), token);

        logger.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == nameof(ILogger.Log));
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
        var repository = RepositoryOf(context);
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
