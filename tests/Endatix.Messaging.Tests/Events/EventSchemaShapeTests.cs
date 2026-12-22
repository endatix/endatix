using Endatix.EventContracts;

namespace Endatix.Messaging.Tests.Events;

public sealed class EventSchemaShapeTests
{
    [Theory]
    [InlineData("""{"type":"integer"}""", "type 'integer'")]
    [InlineData("""{"type":"object","properties":{}}""", "type 'object'")]
    [InlineData("""{"type":["string","null"]}""", "type '[\"string\",\"null\"]'")]
    [InlineData("""{"$ref":"#/$defs/other"}""", "'$ref'")]
    [InlineData("""{"description":"Anything."}""", "no type")]
    [InlineData("""{"type":"string","format":"date-time"}""", "'format'")]
    [InlineData("""{"type":"string","maxLength":5}""", "'maxLength'")]
    [InlineData("""{"type":"array","minItems":1,"uniqueItems":true,"items":{"type":"string"}}""", "a list other than")]
    [InlineData("""{"type":"array","minItems":1,"uniqueItems":false,"items":{"type":"string","enum":["x"]}}""", "a list other than")]
    [InlineData("""{"type":"array","minItems":1,"uniqueItems":true,"items":{"type":"string","enum":["x"],"nullable":true}}""", "'nullable'")]
    public async Task Generate_UnsupportedField_NamesTheFileTheFieldAndTheProblem(string field, string problem)
    {
        // Act
        var generate = () => GenerateAsync($$$"""{"type":"object","properties":{"note":{{{field}}}}}""");

        // Assert
        await generate.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*order.placed.v1.json*'note'*{problem}*");
    }

    [Theory]
    [InlineData("""{"type":"object","properties":{},"additionalProperties":false}""")]
    [InlineData("""{"type":"object"}""")]
    [InlineData("""{"type":"object","properties":{"note":"text"}}""")]
    [InlineData("not json")]
    public async Task Generate_UnsupportedOrMalformedSchema_NamesTheFile(string schema)
    {
        // Act
        var generate = () => GenerateAsync(schema);

        // Assert
        await generate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*order.placed.v1.json*");
    }

    private static async Task GenerateAsync(string schema)
    {
        var folder = Directory.CreateTempSubdirectory("event-schemas");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "order.placed.v1.json"), schema, TestContext.Current.CancellationToken);
            await EventRecordGenerator.GenerateAsync(folder.FullName, TestContext.Current.CancellationToken);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
