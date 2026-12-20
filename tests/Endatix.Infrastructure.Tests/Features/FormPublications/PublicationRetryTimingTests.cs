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
}
