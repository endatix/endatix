using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Endatix.Messaging.Tests;

public sealed class CloudEventTests
{
    private const string FULL_MESSAGE = """
        {
          "specversion": "1.0",
          "id": "184467440737095516",
          "source": "/endatix/core",
          "type": "order.placed",
          "time": "2026-01-15T09:30:00Z",
          "datacontenttype": "application/json",
          "dataschema": "https://example.com/schemas/order.placed.v2.yaml",
          "tenantid": "9007199254740993",
          "traceparent": "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
          "data": { "orderId": "9007199254740993" }
        }
        """;

    [Fact]
    public void Read_FullMessage_ReadsEveryAttribute()
    {
        // Act
        var message = Read(FULL_MESSAGE);

        // Assert
        message.SpecVersion.Should().Be("1.0");
        message.Id.Should().Be("184467440737095516");
        message.Source.Should().Be("/endatix/core");
        message.Type.Should().Be("order.placed");
        message.Time.Should().Be(new DateTimeOffset(2026, 1, 15, 9, 30, 0, TimeSpan.Zero));
        message.DataContentType.Should().Be("application/json");
        message.DataSchema.Should().Be("https://example.com/schemas/order.placed.v2.yaml");
        message.TenantId.Should().Be("9007199254740993");
        message.TraceParent.Should().Be("00-0123456789abcdef0123456789abcdef-0123456789abcdef-01");
        message.Data!.Value.GetRawText().Should().Be("""{ "orderId": "9007199254740993" }""");
    }

    [Fact]
    public void Serialize_FullMessage_WritesTheSameJson()
    {
        // Arrange
        var message = Read(FULL_MESSAGE);

        // Act
        var json = JsonSerializer.SerializeToNode(message);

        // Assert
        JsonNode.DeepEquals(json, WithTimeAsWritten()).Should().BeTrue();
    }

    [Fact]
    public void Serialize_OnlyRequiredAttributes_LeavesTheOthersOut()
    {
        // Arrange
        var message = new CloudEvent { Id = "1", Source = "/endatix/core", Type = "order.placed" };

        // Act
        var json = JsonSerializer.Serialize(message);

        // Assert
        json.Should().Be("""{"specversion":"1.0","id":"1","source":"/endatix/core","type":"order.placed"}""");
    }

    [Theory]
    [InlineData("time")]
    [InlineData("datacontenttype")]
    [InlineData("dataschema")]
    [InlineData("tenantid")]
    [InlineData("traceparent")]
    [InlineData("data")]
    public void Read_OptionalAttributeMissingOrNull_ReadsTheMessage(string attribute)
    {
        // Act
        var withoutIt = Read(Without(attribute));
        var withNull = Read(With(attribute, null));

        // Assert
        JsonSerializer.Serialize(withoutIt).Should().NotContain($"\"{attribute}\":");
        JsonSerializer.Serialize(withNull).Should().Be(JsonSerializer.Serialize(withoutIt));
    }

    [Theory]
    [InlineData("specversion")]
    [InlineData("id")]
    [InlineData("source")]
    [InlineData("type")]
    public void Read_RequiredAttributeMissingNullOrEmpty_NamesTheAttribute(string attribute)
    {
        // Act
        var missing = () => Read(Without(attribute));
        var isNull = () => Read(With(attribute, null));
        var empty = () => Read(With(attribute, ""));

        // Assert
        missing.Should().Throw<InvalidMessageException>().WithMessage($"*{attribute}*");
        isNull.Should().Throw<InvalidMessageException>().WithMessage($"*{attribute}*");
        empty.Should().Throw<InvalidMessageException>().WithMessage($"*{attribute}*");
    }

    [Fact]
    public void Read_OtherSpecVersion_NamesTheVersion()
    {
        // Act
        var read = () => Read(With("specversion", "2.0"));

        // Assert
        read.Should().Throw<InvalidMessageException>().WithMessage("*2.0*");
    }

    [Fact]
    public void Read_UnknownAttribute_IgnoresIt()
    {
        // Act
        var message = Read(With("partitionkey", "a"));

        // Assert
        message.Id.Should().Be("184467440737095516");
    }

    [Fact]
    public void Read_IgnoredAttributeWrittenTwice_ReadsTheMessage()
    {
        // Arrange
        var body = FULL_MESSAGE.Replace("\"id\":", "\"partitionkey\": \"a\", \"partitionkey\": \"b\", \"id\":", StringComparison.Ordinal);

        // Act
        var message = Read(body);

        // Assert
        body.Should().NotBe(FULL_MESSAGE);
        message.Id.Should().Be("184467440737095516");
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    public void Read_NotACloudEvent_ThrowsInvalidMessageException(string body)
    {
        // Act
        var read = () => Read(body);

        // Assert
        read.Should().Throw<InvalidMessageException>().WithMessage("*not a CloudEvent*");
    }

    [Fact]
    public void Read_AttributeWrittenTwice_NamesTheAttribute()
    {
        // Arrange
        var body = FULL_MESSAGE.Replace("\"id\":", "\"id\": \"1\", \"id\":", StringComparison.Ordinal);

        // Act
        var read = () => Read(body);

        // Assert
        read.Should().Throw<InvalidMessageException>().WithMessage("*uplicate*'id'*");
    }

    [Theory]
    [InlineData("""{ "secret": 1, "secret": 2 }""")]
    [InlineData("""{ "name": nsecret }""")]
    public void Read_DataTwiceOrBroken_GivesThePositionWithoutTheBody(string data)
    {
        // Arrange
        var body = FULL_MESSAGE.Replace("""{ "orderId": "9007199254740993" }""", data, StringComparison.Ordinal);

        // Act
        var read = () => Read(body);

        // Assert
        read.Should().Throw<InvalidMessageException>().WithMessage("*not a CloudEvent*line 10*")
            .Which.Message.Should().NotContain("secret");
    }

    [Fact]
    public void ToString_MessageOrDelivery_LeavesTheBodyOut()
    {
        // Arrange
        var message = Read(FULL_MESSAGE.Replace("orderId", "secret", StringComparison.Ordinal));

        // Act
        string[] printed = [message.ToString(), new Delivery(message, 2).ToString()];

        // Assert
        printed.Should().AllSatisfy(text => text.Should()
            .NotContain("secret")
            .And.Contain("Id = 184467440737095516")
            .And.Contain("DataSchema = https://example.com/schemas/order.placed.v2.yaml"));
        printed[1].Should().Contain("DeliveryCount = 2");
    }

    private static CloudEvent Read(string json) => CloudEvent.Read(Encoding.UTF8.GetBytes(json));

    private static JsonObject Parsed() => JsonNode.Parse(FULL_MESSAGE)!.AsObject();

    private static string Without(string attribute)
    {
        var message = Parsed();
        message.Remove(attribute);
        return message.ToJsonString();
    }

    private static string With(string attribute, string? value)
    {
        var message = Parsed();
        message[attribute] = value;
        return message.ToJsonString();
    }

    private static JsonObject WithTimeAsWritten()
    {
        var message = Parsed();
        message["time"] = "2026-01-15T09:30:00+00:00";
        return message;
    }
}
