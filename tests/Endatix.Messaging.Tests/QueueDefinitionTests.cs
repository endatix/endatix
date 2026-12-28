namespace Endatix.Messaging.Tests;

public sealed class QueueDefinitionTests
{
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(" orders")]
    [InlineData("orders ")]
    public void Constructor_NameIsBlankOrPadded_ThrowsArgumentException(string name)
    {
        // Act
        var create = () => new QueueDefinition(name, 2);

        // Assert
        create.Should().Throw<ArgumentException>().WithParameterName("Name");
    }

    [Fact]
    public void Constructor_DeliveryLimitIsNegative_ThrowsArgumentOutOfRangeException()
    {
        // Act
        var create = () => new QueueDefinition("orders", -1);

        // Assert
        create.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("DeliveryLimit");
    }

    [Fact]
    public void Constructor_DeliveryLimitIsZero_KeepsIt()
    {
        // Act
        var queue = new QueueDefinition("orders", 0);

        // Assert
        queue.DeliveryLimit.Should().Be(0);
    }
}
