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
    [InlineData("https://example.com/schemas/order.placed.v2.yaml?download=/raw/1", 2)]
    [InlineData("https://example.com/schemas/order.placed.v2.yaml#/components/schemas/OrderPlacedV2", 2)]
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
    [InlineData("https://example.com/schemas/order.placed.v0.yaml")]
    [InlineData("https://example.com/schemas/order.placed.v02.yaml")]
    [InlineData("https://example.com/schemas/order.placed.v2\0.yaml")]
    [InlineData("https://example.com/schemas/other.yaml?file=/order.placed.v2.yaml")]
    [InlineData("https://example.com/schemas/other.yaml#/order.placed.v2.yaml")]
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
        var data = _message.ReadData<OrderPlacedV2>("order.placed", 2, OrderPlacedV2.Options);

        // Assert
        data.Should().Be(new OrderPlacedV2("7", "web"));
    }

    [Fact]
    public void ReadData_OtherEventType_NamesBothTypes()
    {
        // Arrange
        var message = _message with { Type = "order.cancelled" };

        // Act
        var read = () => message.ReadData<OrderPlacedV2>("order.placed", 2, OrderPlacedV2.Options);

        // Assert
        read.Should().Throw<InvalidMessageException>().WithMessage("*'order.placed' version 2*'order.cancelled'*");
    }

    [Theory]
    [InlineData("https://example.com/schemas/order.placed.v3.yaml", "3")]
    [InlineData("https://example.com/schemas/order.placed.v20.yaml", "20")]
    [InlineData("https://example.com/schemas/preorder.placed.v2.yaml", "unknown")]
    [InlineData("", "unknown")]
    [InlineData(null, "unknown")]
    public void ReadData_OtherVersion_NamesBothVersions(string? dataSchema, string actual)
    {
        // Arrange
        var message = _message with { DataSchema = dataSchema };

        // Act
        var read = () => message.ReadData<OrderPlacedV2>("order.placed", 2, OrderPlacedV2.Options);

        // Assert
        read.Should().Throw<InvalidMessageException>()
            .WithMessage($"*'order.placed' version 2*'order.placed' version {actual} *'{dataSchema}'*");
    }

    [Theory]
    [InlineData("""{"channel":"web"}""", "orderId", typeof(ArgumentNullException))]
    [InlineData("""{"orderId":null,"channel":"web"}""", "orderId", typeof(ArgumentNullException))]
    [InlineData("""{"orderId":"secret","channel":"web"}""", "orderId", typeof(ArgumentException))]
    [InlineData("""{"orderId":"7","channel":"secret"}""", "value", typeof(JsonException))]
    [InlineData("""{"orderId":7,"channel":"web"}""", "value", typeof(JsonException))]
    public void ReadData_TypeRefusesTheBody_GivesAReasonWithoutTheBody(string data, string reason, Type cause)
    {
        // Arrange
        var message = _message with { Data = JsonElement.Parse(data) };

        // Act
        var read = () => message.ReadData<OrderPlacedV2>("order.placed", 2, OrderPlacedV2.Options);

        // Assert
        var refusal = read.Should().Throw<InvalidMessageException>()
            .WithMessage($"The data of 'order.placed' is not a valid OrderPlacedV2: *{reason}*").Which;
        refusal.Message.Should().NotContain("secret");
        refusal.InnerException.Should().BeOfType(cause);
    }

    [Fact]
    public void ReadData_NoData_SaysSo()
    {
        // Arrange
        var message = _message with { Data = null };

        // Act
        var read = () => message.ReadData<OrderPlacedV2>("order.placed", 2, OrderPlacedV2.Options);

        // Assert
        read.Should().Throw<InvalidMessageException>().WithMessage("*'order.placed' has no data*");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void ReadData_TypeMissing_DoesNotBlameTheMessage(string? type)
    {
        // Act
        var read = () => _message.ReadData<OrderPlacedV2>(type!, 2, OrderPlacedV2.Options);

        // Assert
        read.Should().Throw<ArgumentException>().WithParameterName(nameof(type));
    }

    [Fact]
    public void ReadData_OptionsMissing_DoesNotBlameTheMessage()
    {
        // Act
        var read = () => _message.ReadData<OrderPlacedV2>("order.placed", 2, null!);

        // Assert
        read.Should().Throw<ArgumentNullException>().WithParameterName("options");
    }
}
