using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.FormPublications;
using FluentAssertions;

namespace Endatix.Infrastructure.Tests.Features.FormPublications;

public sealed class PublicationRetryTimingTests
{
    [Fact]
    public void A_job_retry_waits_at_least_the_longest_stage_claim()
    {
        // Act
        var defaults = PublicationRegistration.JobDefaults;

        // Assert
        defaults.MaxAttempts.Should().Be(3);
        defaults.BackoffBaseSeconds.Should().BeGreaterThanOrEqualTo(PublicationProgress.STAGE_CLAIM_SECONDS)
            .And.BeGreaterThanOrEqualTo(PublicationProgress.COMMIT_CLAIM_SECONDS);
    }

    [Fact]
    public async Task A_delivery_that_could_not_settle_retries_after_the_longest_claim()
    {
        // Arrange
        var now = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
        var clock = new FixedClock(now);

        // Act
        var outcome = await PublicationJobOutcome.Of(Task.FromException(PublicationRetryException.StagePending()), clock);

        // Assert
        var retry = outcome.Should().BeOfType<JobOutcome.Retry>().Subject;
        retry.At.Should().Be(now.AddSeconds(PublicationProgress.COMMIT_CLAIM_SECONDS));
    }

    [Fact]
    public async Task A_delivery_that_ran_completes_its_job_and_other_errors_still_throw()
    {
        // Act
        var completed = await PublicationJobOutcome.Of(Task.CompletedTask);
        var broken = () => PublicationJobOutcome.Of(Task.FromException(new InvalidOperationException("broken")));

        // Assert
        completed.Should().Be(JobOutcome.Success);
        await broken.Should().ThrowAsync<InvalidOperationException>();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
