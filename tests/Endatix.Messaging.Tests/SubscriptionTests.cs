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
        var create = () => new Subscription("orders", deadline);

        // Assert
        create.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("HandlerDeadline");
    }
}
