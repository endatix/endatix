namespace Endatix.Messaging.Tests;

public sealed class SubscriptionTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_HandlerDeadlineIsNotPositive_ThrowsArgumentOutOfRangeException(int milliseconds)
    {
        // Arrange
        var deadline = TimeSpan.FromMilliseconds(milliseconds);

        // Act
        var create = () => new Subscription("orders", 1, deadline);

        // Assert
        create.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("HandlerDeadline");
    }

    [Fact]
    public void Constructor_FreeSlotsIsNegative_ThrowsArgumentOutOfRangeException()
    {
        // Act
        var create = () => new Subscription("orders", -1, TimeSpan.FromSeconds(1));

        // Assert
        create.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("FreeSlots");
    }
}
