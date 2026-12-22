using System.Text.Json;

namespace Endatix.Messaging.Tests;

public sealed class ReadDataTests
{
    private sealed record OrderPlaced : IEventData
    {
        public static string EventType => "order.placed";
        public static int Version => 2;
        public required string OrderId { get; init; }
    }

    private static readonly CloudEvent _message = new()
    {
        Id = "1",
        Source = "/endatix/core",
        Type = "order.placed",
        DataSchema = "https://example.com/schemas/order.placed.v2.json",
        Data = JsonElement.Parse("""{"OrderId":"7"}""")
    };

    [Theory]
    [InlineData("https://example.com/schemas/order.placed.v2.json")]
    [InlineData("https://self-hosted.example/order.placed.v2.json")]
    public void ReadData_KnownVersion_ReadsTheBodyWhateverTheHost(string dataSchema)
    {
        // Arrange
        var message = _message with { DataSchema = dataSchema };

        // Act
        var data = message.ReadData<OrderPlaced>();

        // Assert
        data.OrderId.Should().Be("7");
    }

    [Fact]
    public void ReadData_OtherEventType_NamesBothTypes()
    {
        // Arrange
        var message = _message with { Type = "order.cancelled" };

        // Act
        var read = () => message.ReadData<OrderPlaced>();

        // Assert
        read.Should().Throw<InvalidMessageException>().WithMessage("*order.placed*order.cancelled*");
    }

    [Theory]
    [InlineData("https://example.com/schemas/order.placed.v3.json")]
    [InlineData("https://example.com/schemas/order.placed.v20.json")]
    [InlineData("https://example.com/schemas/preorder.placed.v2.json")]
    [InlineData("")]
    [InlineData(null)]
    public void ReadData_UnknownVersion_NamesTheVersionItReads(string? dataSchema)
    {
        // Arrange
        var message = _message with { DataSchema = dataSchema };

        // Act
        var read = () => message.ReadData<OrderPlaced>();

        // Assert
        read.Should().Throw<InvalidMessageException>().WithMessage($"*order.placed.v2.json*'{dataSchema}'*");
    }

    [Fact]
    public void ReadData_NoData_SaysSo()
    {
        // Arrange
        var message = _message with { Data = null };

        // Act
        var read = () => message.ReadData<OrderPlaced>();

        // Assert
        read.Should().Throw<InvalidMessageException>().WithMessage("*no data*");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"OrderId":null}""")]
    public void ReadData_RequiredFieldMissingOrNull_NamesTheField(string data)
    {
        // Arrange
        var message = _message with { Data = JsonElement.Parse(data) };

        // Act
        var read = () => message.ReadData<OrderPlaced>();

        // Assert
        read.Should().Throw<InvalidMessageException>().WithMessage("*OrderId*");
    }

    [Fact]
    public void ReadData_FieldWrittenTwice_ThrowsInvalidMessageException()
    {
        // Arrange
        var message = _message with { Data = JsonElement.Parse("""{"OrderId":"7","OrderId":"8"}""") };

        // Act
        var read = () => message.ReadData<OrderPlaced>();

        // Assert
        read.Should().Throw<InvalidMessageException>().WithMessage("*uplicate*");
    }

    [Theory]
    [InlineData("order.placed", "https://example.com/schemas/order.placed.v2.json", true)]
    [InlineData("order.placed", "https://example.com/schemas/order.placed.v1.json", false)]
    [InlineData("order.placed", null, false)]
    [InlineData("order.cancelled", "https://example.com/schemas/order.placed.v2.json", false)]
    public void Carries_EventAndVersion_TellsWhetherTheRecordCanReadIt(string type, string? dataSchema, bool expected)
    {
        // Arrange
        var message = _message with { Type = type, DataSchema = dataSchema };

        // Act
        var carries = message.Carries<OrderPlaced>();

        // Assert
        carries.Should().Be(expected);
    }
}
