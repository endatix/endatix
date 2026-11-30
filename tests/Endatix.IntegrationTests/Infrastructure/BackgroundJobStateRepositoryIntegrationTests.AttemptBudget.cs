using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class BackgroundJobStateRepositoryIntegrationTests
{
    // Two recoveries of one row, interleaved the way JobAttemptClaimer.ClaimAsync allows: R1's spent check and its
    // claim are two statements, and R2 reclaims between them. The row is Processing at attempt 2 of 3.
    [Fact]
    public async Task CompetingRecoveries_StartNoAttemptPastMaxAttempts()
    {
        var token = TestContext.Current.CancellationToken;
        using var scope = fixture.Factory.Services.CreateScope();
        var context = JobsContext(scope);
        var id = await SeedAsync(context, token, status: JobStatus.Processing, attemptCount: KnownMaxAttempts - 1);
        var job = new ReclaimableJob(id, KnownJobType);
        var repository = new BackgroundJobStateRepository(context);
        var recovery = new JobClaim(job, Now, KnownMaxAttempts, Recovering: true);

        var spent = await repository.TryDeadLetterSpentAsync(new AttemptRef(job, KnownMaxAttempts), FailureAt(FailureMessage), token);
        var second = await repository.TryClaimAsync(recovery, token);
        var first = await repository.TryClaimAsync(recovery, token);

        spent.Should().BeFalse();
        second!.AttemptCount.Should().Be(KnownMaxAttempts);
        first.Should().BeNull("attempt {0} would exceed MaxAttempts {1}", first?.AttemptCount, KnownMaxAttempts);
        var row = await ReadAsync(context, id, token);
        row.Status.Should().Be(JobStatus.Processing);
        row.AttemptCount.Should().Be(KnownMaxAttempts);
    }
}
