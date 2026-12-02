using System.Text.Json;
using System.Text.Json.Nodes;
using Endatix.Modules.Reporting.Features.FlattenedSubmission;
using Endatix.Modules.Reporting.Features.FormSchema.Choices;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;

namespace Endatix.Modules.Reporting.Tests.Features.FormSchema.Choices;

public sealed class RankingChoiceCommentTests
{
    private const string DEFINITION = """
        {"pages":[{"elements":[{"type":"ranking","name":"q","choices":["no",{"value":"yes","showCommentArea":true}]}]}]}
        """;

    [Fact]
    public void CompilePersisted_MergeOverAMapWithoutRankingComments_AddsTheCommentColumnAndFillsAnExistingRow()
    {
        // Arrange
        FormSchemaCompiler compiler = new();
        var current = compiler.CompilePersisted(DEFINITION);
        var published = WithoutChoiceComments(current.FlatteningMapJson);
        using var stored = JsonDocument.Parse("""{"q":[{"value":"yes","comment":"Stored text"},{"value":"no"}]}""");

        // Act
        var merged = compiler.CompilePersisted(DEFINITION, published, current.CodebookJson);
        var row = FlattenedSubmissionFlattener.Flatten(
            stored.RootElement, merged.FlatteningMap, ChoiceCatalogs.Read(merged.CodebookJson, true, DEFINITION));

        // Assert
        merged.FlatteningMap.Columns.Select(column => column.Key).Should().Equal("q__no", "q__yes", "q__yes__comment");
        row["q__yes__comment"]?.GetString().Should().Be("Stored text");
    }

    [Theory]
    [InlineData("""{"q":[{"value":"no"},{"value":"yes"}]}""")]
    [InlineData("""{"q":[]}""")]
    [InlineData("{}")]
    [InlineData("""{"q":[{"value":"no","comment":"On another choice"},{"value":"yes"}]}""")]
    [InlineData("""{"q":{"value":"yes","comment":"Not a ranking's shape"}}""")]
    public void Flatten_RankingWithNoTextForTheChoice_LeavesTheCommentEmpty(string raw)
    {
        // Arrange
        FormSchemaCompiler compiler = new();
        var schema = compiler.CompilePersisted(DEFINITION);
        using var answer = JsonDocument.Parse(raw);

        // Act
        var row = FlattenedSubmissionFlattener.Flatten(
            answer.RootElement, schema.FlatteningMap, ChoiceCatalogs.Read(schema.CodebookJson, true, DEFINITION));

        // Assert
        row["q__yes__comment"].Should().BeNull();
    }

    [Fact]
    public void Flatten_RankingStoringItemsUnderValuePropertyName_ReadsTheCommentBesideTheItem()
    {
        // Arrange
        const string definition = """
            {"pages":[{"elements":[{"type":"ranking","name":"q","valuePropertyName":"brand","choices":["no",{"value":"yes","showCommentArea":true}]}]}]}
            """;
        FormSchemaCompiler compiler = new();
        var schema = compiler.CompilePersisted(definition);
        using var answer = JsonDocument.Parse("""{"q":[{"brand":"no"},{"brand":"yes","comment":"Stored text"}]}""");

        // Act
        var row = FlattenedSubmissionFlattener.Flatten(
            answer.RootElement, schema.FlatteningMap, ChoiceCatalogs.Read(schema.CodebookJson, true, definition));

        // Assert
        row["q__yes__comment"]?.GetString().Should().Be("Stored text");
    }

    [Fact]
    public void Flatten_RankingInAnIndexedPanel_ReadsEachPanelItemsComment()
    {
        // Arrange
        const string definition = """
            {"pages":[{"elements":[{"type":"paneldynamic","name":"visits","panelCount":2,"templateElements":[
              {"type":"ranking","name":"q","choices":["no",{"value":"yes","showCommentArea":true}]}]}]}]}
            """;
        FormSchemaCompiler compiler = new();
        var schema = compiler.CompilePersisted(definition);
        using var answer = JsonDocument.Parse("""{"visits":[{"q":[{"value":"yes","comment":"First visit"},{"value":"no"}]},{"q":[{"value":"no"},{"value":"yes"}]}]}""");

        // Act
        var row = FlattenedSubmissionFlattener.Flatten(
            answer.RootElement, schema.FlatteningMap, ChoiceCatalogs.Read(schema.CodebookJson, true, definition));

        // Assert
        row["visits__0__q__yes__comment"]?.GetString().Should().Be("First visit");
        row["visits__1__q__yes__comment"].Should().BeNull();
    }

    [Theory]
    [InlineData("""{"type":"ranking","name":"q","choices":["no","yes"]}""")]
    [InlineData("""{"type":"ranking","name":"q","choicesFromQuestion":"source","choices":[{"value":"yes","showCommentArea":true}]}""")]
    public void CompilePersisted_RankingWithoutAnInlineCommentBox_AddsNoCommentColumn(string ranking)
    {
        // Arrange
        var definition = $$"""
            {"pages":[{"elements":[{"type":"checkbox","name":"source","choices":["no","yes"]},{{ranking}}]}]}
            """;

        // Act
        var schema = new FormSchemaCompiler().CompilePersisted(definition);

        // Assert
        schema.FlatteningMap.Columns.Should().NotContain(column => column.Kind == FormSchemaColumnKind.ChoiceComment);
    }

    // A map compiled before #2017 had no comment column for a ranking choice.
    private static string WithoutChoiceComments(string flatteningMapJson)
    {
        var map = JsonNode.Parse(flatteningMapJson)!.AsObject();
        var columns = map["columns"]!.AsArray();
        foreach (var comment in columns.Where(column => column!["kind"]!.GetValue<string>() == nameof(FormSchemaColumnKind.ChoiceComment)).ToList())
        {
            columns.Remove(comment);
        }

        return map.ToJsonString();
    }
}
