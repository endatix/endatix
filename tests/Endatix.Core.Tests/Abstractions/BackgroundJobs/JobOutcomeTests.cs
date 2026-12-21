using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Tests.Abstractions.BackgroundJobs;

public class JobOutcomeTests
{
    [Fact]
    public void FromResult_Success_Succeeds()
    {
        // Act
        var outcome = JobOutcome.FromResult(Result.Success());

        // Assert
        outcome.Should().BeOfType<JobOutcome.Succeeded>();
    }

    [Fact]
    public void FromResult_ValidationFailure_FailsWithItsMessagesJoined()
    {
        // Act
        var outcome = JobOutcome.FromResult(
            Result.Invalid(new ValidationError("The form has no schema."), new ValidationError("The form is archived.")));

        // Assert — the reason the row records, as before handlers returned outcomes.
        outcome.Should().Be(new JobOutcome.Failed("The form has no schema.\nThe form is archived."));
    }

    [Fact]
    public void FromResult_ErrorFailure_FailsWithItsErrors()
    {
        // Act
        var outcome = JobOutcome.FromResult(Result.Error("The export could not be written."));

        // Assert
        outcome.Should().Be(new JobOutcome.Failed("The export could not be written."));
    }

    [Fact]
    public void FromResult_FailureWithoutMessage_FailsWithTheStandIn()
    {
        // Act
        var outcome = JobOutcome.FromResult(Result.Invalid(new ValidationError(" ")));

        // Assert
        outcome.Should().Be(new JobOutcome.Failed(JobOutcome.FAILED_WITHOUT_MESSAGE));
    }
}
