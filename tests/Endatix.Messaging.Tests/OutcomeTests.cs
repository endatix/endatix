namespace Endatix.Messaging.Tests;

public sealed class OutcomeTests
{
    [Fact]
    public void GiveUp_WithReason_CarriesTheReason()
    {
        // Act
        var outcome = Outcome.GiveUp("Unknown version.");

        // Assert
        outcome.Kind.Should().Be(OutcomeKind.GiveUp);
        outcome.Reason.Should().Be("Unknown version.");
    }

    [Fact]
    public void GiveUp_WithoutReason_ThrowsArgumentException()
    {
        // Act
        var giveUp = () => Outcome.GiveUp(" ");

        // Assert
        giveUp.Should().Throw<ArgumentException>().WithParameterName("reason");
    }
}
