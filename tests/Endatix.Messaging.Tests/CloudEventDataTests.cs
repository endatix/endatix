using System.Text.Json;

namespace Endatix.Messaging.Tests;

public sealed class CloudEventDataTests
{
    private static readonly CloudEvent _message = new()
    {
        Id = "1",
        Source = "/endatix/core",
        Type = "order.placed",
        DataSchema = "https://example.com/schemas/order.placed.v2.yaml",
        Data = JsonElement.Parse("""{"orderId":"7","channel":"web","added":1}""")
    };

    [Theory]
    [InlineData("https://example.com/schemas/order.placed.v2.yaml", 2)]
    [InlineData("https://self-hosted.example/order.placed.v20.yaml", 20)]
    [InlineData("order.placed.v1.yaml", 1)]
    public void DataVersion_SchemaOfThisEvent_ReadsTheVersionWhateverTheHost(string dataSchema, int expected)
    {
        // Arrange
        var message = _message with { DataSchema = dataSchema };

        // Act
        var version = message.DataVersion;

        // Assert
        version.Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://example.com/schemas/order.cancelled.v2.yaml")]
    [InlineData("https://example.com/schemas/preorder.placed.v2.yaml")]
    [InlineData("https://example.com/schemas/order.placed.v2.json")]
    [InlineData("https://example.com/schemas/order.placed.yaml")]
    [InlineData("https://example.com/schemas/order.placed.v.yaml")]
    [InlineData("https://example.com/schemas/order.placed.v-2.yaml")]
    [InlineData("https://example.com/schemas/order.placed.v2.1.yaml")]
    [InlineData("https://example.com/schemas/order.placed.v99999999999.yaml")]
    [InlineData("https://example.com/order.placed.v2.yaml/other")]
    public void DataVersion_NoVersionOfThisEvent_IsNull(string? dataSchema)
    {
        // Arrange
        var message = _message with { DataSchema = dataSchema };

        // Act
        var version = message.DataVersion;

        // Assert
        version.Should().BeNull();
    }

    [Fact]
    public void Serialize_DataVersion_LeavesItOut()
    {
        // Act
        var json = JsonSerializer.Serialize(_message);

        // Assert
        json.Should().NotContain(nameof(CloudEvent.DataVersion));
    }

    [Fact]
    public void ReadData_ValidBody_ReadsItWithTheGivenOptions()
    {
        // Act
        var data = _message.ReadData<OrderPlacedV2>(OrderPlacedV2.Options);

        // Assert
        data.Should().Be(new OrderPlacedV2("7", "web"));
    }

    [Theory]
    [InlineData("""{"channel":"web"}""", "*orderId*")]
    [InlineData("""{"orderId":null,"channel":"web"}""", "*orderId*")]
    [InlineData("""{"orderId":"7","channel":"other"}""", "*fixed list*")]
    [InlineData("""{"orderId":7,"channel":"web"}""", "*OrderPlacedV2*")]
    public void ReadData_TypeRefusesTheBody_ThrowsInvalidMessageExceptionWithTheReason(string data, string reason)
    {
        // Arrange
        var message = _message with { Data = JsonElement.Parse(data) };

        // Act
        var read = () => message.ReadData<OrderPlacedV2>(OrderPlacedV2.Options);

        // Assert
        read.Should().Throw<InvalidMessageException>()
            .WithMessage("The data of 'order.placed' is not a valid OrderPlacedV2*")
            .WithMessage(reason);
    }

    [Fact]
    public void ReadData_NoData_SaysSo()
    {
        // Arrange
        var message = _message with { Data = null };

        // Act
        var read = () => message.ReadData<OrderPlacedV2>(OrderPlacedV2.Options);

        // Assert
        read.Should().Throw<InvalidMessageException>().WithMessage("*'order.placed' has no data*");
    }

    [Fact]
    public void ReadData_OptionsMissing_DoesNotBlameTheMessage()
    {
        // Act
        var read = () => _message.ReadData<OrderPlacedV2>(null!);

        // Assert
        read.Should().Throw<ArgumentNullException>().WithParameterName("options");
    }
}
