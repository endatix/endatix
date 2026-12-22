using System.Text.Json;
using System.Text.Json.Nodes;
using Endatix.Messaging.Events;
using NJsonSchema;

namespace Endatix.Messaging.Tests.Events;

/// <summary>What a generated record does with each field shape, next to what its schema says.</summary>
public sealed class GeneratedShapesTests
{
    private const string FILE_NAME = "fixture.shapes.v1.json";

    private static readonly FixtureShapesV1 _full = new()
    {
        Id = "1",
        State = FixtureShapesV1State.Y,
        Note = "text",
        Count = 5,
        Ratio = 0.5,
        Flag = false,
        At = new DateTimeOffset(2026, 1, 15, 9, 30, 0, TimeSpan.FromHours(2)),
        Mode = FixtureShapesV1Mode.OnHold,
        Kinds = [FixtureShapesV1Kinds.Y, FixtureShapesV1Kinds.X]
    };

    [Fact]
    public async Task Serialize_OnlyRequiredFields_LeavesTheOptionalOnesOut()
    {
        // Arrange
        var record = new FixtureShapesV1 { Id = "1", State = FixtureShapesV1State.X };

        // Act
        var json = JsonSerializer.Serialize(record);

        // Assert
        JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse("""{"id":"1","state":"x"}""")).Should().BeTrue(json);
        (await SchemaAsync()).Validate(json).Should().BeEmpty();
        Read(json).Should().Be(record);
    }

    [Fact]
    public async Task Serialize_EveryField_MatchesTheSchemaAndReadsBack()
    {
        // Act
        var json = JsonSerializer.Serialize(_full);

        // Assert
        var fields = JsonNode.Parse(json)!.AsObject();
        fields.Should().HaveCount(9);
        fields["state"]!.GetValue<string>().Should().Be("y");
        fields["mode"]!.GetValue<string>().Should().Be("on-hold");
        (await SchemaAsync()).Validate(json).Should().BeEmpty();
        Read(json).Should().BeEquivalentTo(_full);
    }

    [Theory]
    [InlineData("id", "null")]
    [InlineData("state", "null")]
    [InlineData("state", "\"x,y\"")]
    [InlineData("state", "99")]
    [InlineData("state", "1")]
    [InlineData("state", "\"1\"")]
    [InlineData("state", "\"X\"")]
    [InlineData("state", "\"z\"")]
    [InlineData("mode", "null")]
    [InlineData("mode", "\"x,y\"")]
    [InlineData("mode", "99")]
    [InlineData("mode", "\"X\"")]
    [InlineData("mode", "\"OnHold\"")]
    [InlineData("mode", "\"z\"")]
    [InlineData("kinds", "null")]
    [InlineData("kinds", "[]")]
    [InlineData("kinds", "[\"x,y\"]")]
    [InlineData("note", "null")]
    [InlineData("note", "1")]
    [InlineData("count", "null")]
    [InlineData("count", "\"1\"")]
    [InlineData("count", "1.5")]
    [InlineData("ratio", "null")]
    [InlineData("ratio", "\"0.5\"")]
    [InlineData("flag", "null")]
    [InlineData("flag", "\"true\"")]
    [InlineData("at", "null")]
    [InlineData("at", "\"yesterday\"")]
    public async Task Read_ValueTheSchemaRefuses_IsRefusedNamingTheField(string field, string value)
    {
        // Arrange
        var json = FullWith(field, value);
        var schema = await SchemaAsync();

        // Act
        var read = () => Read(json);

        // Assert
        schema.Validate(json).Should().NotBeEmpty();
        read.Should().Throw<InvalidMessageException>().WithMessage($"*$.{field}*");
    }

    [Fact]
    public void Read_UnknownFieldIsNull_IgnoresIt()
    {
        // Act
        var record = Read(FullWith("addedLater", "null"));

        // Assert
        record.Should().BeEquivalentTo(_full);
    }

    private static Task<JsonSchema> SchemaAsync() => JsonSchema.FromFileAsync(
        Path.Combine(EventContractFiles.FixtureFolder, FILE_NAME), TestContext.Current.CancellationToken);

    private static string FullWith(string field, string value)
    {
        var data = JsonSerializer.SerializeToNode(_full)!.AsObject();
        data[field] = JsonNode.Parse(value);
        return data.ToJsonString();
    }

    private static FixtureShapesV1 Read(string json) => new CloudEvent
    {
        Id = "1",
        Source = "/endatix/tests",
        Type = "fixture.shapes",
        DataSchema = $"https://example.com/schemas/{FILE_NAME}",
        Data = JsonElement.Parse(json)
    }.ReadData<FixtureShapesV1>();
}
