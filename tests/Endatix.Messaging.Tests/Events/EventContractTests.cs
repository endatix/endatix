namespace Endatix.Messaging.Tests.Events;

/// <summary>What holds for every event in <c>contracts/events</c>.</summary>
public sealed class EventContractTests
{
    public static TheoryData<string> Schemas => [.. EventContractFiles.SchemaNames];

    [Theory]
    [MemberData(nameof(Schemas))]
    public async Task Example_EverySchema_ValidatesAndNamesItsSchema(string name)
    {
        // Arrange
        var schema = await EventContractFiles.SchemaAsync(name);

        // Act
        var example = EventContractFiles.Example(name);

        // Assert
        schema.Validate(example.Data!.Value.GetRawText()).Should().BeEmpty();
        example.DataSchema.Should().Be(EventContractFiles.SchemaId(name)).And.EndWith($"/{name}");
        name.Should().StartWith($"{example.Type}.v");
    }

    [Theory]
    [MemberData(nameof(Schemas))]
    public void AsyncApi_EverySchema_IsListed(string name)
    {
        // Act
        var asyncApi = EventContractFiles.AsyncApi();

        // Assert
        asyncApi.Should().Contain($"$ref: ./{name}").And.Contain($"$ref: ./examples/{name}");
    }
}
