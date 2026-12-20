using System.Text.Json;
using System.Text.Json.Nodes;
using Endatix.Modules.Reporting.Features.FlattenedSubmission;
using Endatix.Modules.Reporting.Features.FormSchema.Choices;
using Endatix.Modules.Reporting.Features.FormSchema.Codebook;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Endatix.Modules.Reporting.Shared.SurveyJs;
using Endatix.Modules.Reporting.Tests.Features.Export.Integrations.Crunch;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Tests.Features.FormSchema;

/// <summary>
/// Schemas that 0.9.3 stored for a string-only radio matrix, merged by this version. The stored row map is what
/// the stored rows carry, so a merge rebuilds the matrix's book from it.
/// </summary>
public sealed class MatrixStringSchemaFrom093Tests
{
    private const string UNRELATED_QUESTION = """,{"type":"text","name":"note"}""";

    private static string Definition(string columns, bool unrelatedQuestion = false) =>
        $$"""{"elements":[{"type":"matrix","name":"m","rows":["r"],"columns":{{columns}}}{{(unrelatedQuestion ? UNRELATED_QUESTION : "")}}]}""";

    // What 0.9.3 stored after a second merge: MergedFormSchema.MergeAppendOnly kept the first row map, and
    // PublishedMatrixCategories.Merge returned the current book for a string-only matrix, so its IDs follow today's
    // order. That book is a fresh compile of the second definition without the typedMatrixCodes marker, the only
    // difference this version's codebook writer makes for it.
    private static PersistedSchemaJson StoredBy093(string first, string second)
    {
        var compiler = new FormSchemaCompiler();
        var map = compiler.CompilePersisted(Definition(first)).FlatteningMapJson;
        var book = JsonNode.Parse(compiler.CompilePersisted(Definition(second)).CodebookJson)!;
        book["questions"]!["m"]!.AsObject().Remove("typedMatrixCodes");
        return new(map, book.ToJsonString());
    }

    private sealed record Revision(string First, string Second, string Next, bool UnrelatedQuestion, string[] Book);

    private static readonly Dictionary<string, Revision> _revisions = new()
    {
        // 0.9.3 published c=2 while the rows held 3.
        ["removal"] = new("""["a","b","c"]""", """["a","c"]""", """["a","c"]""", false, ["a", "b", "c"]),
        ["removal, then an unrelated edit"] = new("""["a","b","c"]""", """["a","c"]""", """["a","c"]""", true, ["a", "b", "c"]),
        ["removal, then an append"] = new("""["a","b","c"]""", """["a","c"]""", """["a","c","d"]""", false, ["a", "b", "c", "d"]),
        ["mid-list insert"] = new("""["a","c"]""", """["a","b","c"]""", """["a","b","c"]""", false, ["a", "c", "b"]),
        ["reorder"] = new("""["a","b"]""", """["b","a"]""", """["b","a"]""", false, ["a", "b"]),
        ["value change"] = new("""["a","b","c"]""", """["a","x","c"]""", """["a","x","c"]""", false, ["a", "b", "c", "x"]),
    };

    public static TheoryData<string> Revisions => [.. _revisions.Keys];

    [Theory]
    [MemberData(nameof(Revisions))]
    public void Merge_093BookAfterRemovalInsertReorderOrValueChange_RebuildsTheBookFromTheStoredRows(string edit)
    {
        // Arrange
        var revision = _revisions[edit];
        var stored = StoredBy093(revision.First, revision.Second);

        // Act
        var merged = new FormSchemaCompiler().CompilePersisted(
            Definition(revision.Next, revision.UnrelatedQuestion), stored.FlatteningMap, stored.Codebook);

        // Assert
        BookOrder(merged.CodebookJson).Should().Equal(revision.Book);
        merged.FlatteningMap.Columns.Single(c => c.Key == "m__r").MatrixColumnChoices.Should().Equal(revision.Book);
    }

    [Fact]
    public void Merge_093BookAfterRemoval_KeepsTheStoredOrdinalForEveryResponse()
    {
        // Arrange
        var stored = StoredBy093("""["a","b","c"]""", """["a","c"]""");
        var compiler = new FormSchemaCompiler();

        // Act
        var merged = compiler.CompilePersisted(Definition("""["a","c"]"""), stored.FlatteningMap, stored.Codebook);
        var again = compiler.CompilePersisted(Definition("""["a","c"]"""), merged.FlatteningMapJson, merged.CodebookJson);

        // Assert
        merged.FlatteningMapJson.Should().Be(stored.FlatteningMap);
        Flatten(again, "c").Should().Be(3);
        Flatten(again, "a").Should().Be(1);
        using var book = JsonDocument.Parse(again.CodebookJson);
        var b = book.RootElement.GetProperty("questions").GetProperty("m").GetProperty("columns").EnumerateArray()
            .Single(c => c.GetProperty("value").GetString() == "b");
        b.GetProperty("id").GetInt32().Should().Be(2);
        b.GetProperty("text").GetProperty("default").GetString().Should().Be("b");
        book.RootElement.GetProperty("questions").GetProperty("m").TryGetProperty("typedMatrixCodes", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Shoji_093BookAfterRemoval_NamesEachStoredOrdinalByTheRebuiltBook()
    {
        // Arrange
        var stored = StoredBy093("""["a","b","c"]""", """["a","c"]""");
        var merged = new FormSchemaCompiler().CompilePersisted(Definition("""["a","c"]"""), stored.FlatteningMap, stored.Codebook);
        FormSchemaEntity schema = new(1, 100, 1, merged.FlatteningMapJson, merged.CodebookJson);

        // Act
        using var shoji = JsonDocument.Parse(await CrunchExport.ShojiCodebookAsync(schema, TestContext.Current.CancellationToken));

        // Assert
        var categories = shoji.RootElement.GetProperty("body").GetProperty("table").GetProperty("metadata").GetProperty("m")
            .GetProperty("categories").EnumerateArray().ToDictionary(c => c.GetProperty("id").GetInt32(), c => c.GetProperty("name").GetString());
        categories.Should().Contain(1, "a").And.Contain(2, "b").And.Contain(3, "c");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Merge_NumericColumnAfterRebuild_RecoversFromFullHistoryWithoutAnIntermediateMerge(bool fullHistory)
    {
        // Arrange
        var compiler = new FormSchemaCompiler();
        var stored = StoredBy093("""["a","b","c"]""", """["a","c"]""");
        var rebuilt = compiler.CompilePersisted(Definition("""["a","c"]"""), stored.FlatteningMap, stored.Codebook);
        string[] definitions = fullHistory ? [Definition("""["a","b","c"]"""), Definition("""["a","c"]""")] : [Definition("""["a","c"]""")];
        MatrixRevisionHistory history = new(rebuilt.FlatteningMap, definitions);

        // Act
        var compile = () => compiler.CompileMergeWithHistory(
            Definition("""[80,"a","c"]"""), new(rebuilt.FlatteningMapJson, rebuilt.CodebookJson), history);

        // Assert
        if (fullHistory)
        {
            BookOrder(compile().CodebookJson).Should().Equal("a", "b", "c", "80");
        }
        else
        {
            compile.Should().Throw<MatrixHistoryRequiredException>();
        }
    }

    [Fact]
    public void Merge_093RowsThatDisagreeWithEachOther_Refuses()
    {
        // Arrange
        // Row r kept its first map [a,b,c]; row s, added after b was removed, took [a,c]. No book explains both.
        var compiler = new FormSchemaCompiler();
        var definition = """{"elements":[{"type":"matrix","name":"m","rows":["r","s"],"columns":["a","c"]}]}""";
        var compiled = compiler.CompilePersisted(definition);
        var map = JsonNode.Parse(compiled.FlatteningMapJson)!;
        map["columns"]!.AsArray().Single(c => (string?)c!["key"] == "m__r")!["matrixColumnChoices"] = new JsonArray("a", "b", "c");
        var book = JsonNode.Parse(compiled.CodebookJson)!;
        book["questions"]!["m"]!.AsObject().Remove("typedMatrixCodes");

        // Act
        var merge = () => compiler.CompilePersisted(definition, map.ToJsonString(), book.ToJsonString());

        // Assert
        merge.Should().Throw<ReportingSchemaAliasConflictException>().Which.Detail.Should().Be(
            "Cannot establish distinct, continuous category identities for reporting matrix 'm'. " +
            "The previous reporting schema was retained.");
    }

    [Theory]
    [InlineData("""["a","b"]""", """["a","b","c"]""")]
    [InlineData("""[{"value":"a","text":"A"},"b","c"]""", """[{"value":"a","text":"Alpha"},"b","c"]""")]
    public void Merge_093BookAfterAppendOrLabelEdit_AppendsTheNextChoice(string first, string second)
    {
        // Arrange
        var stored = StoredBy093(first, second);

        // Act
        var merged = new FormSchemaCompiler().CompilePersisted(
            Definition("""["a","b","c","d"]"""), stored.FlatteningMap, stored.Codebook);

        // Assert
        merged.FlatteningMap.Columns.Single(c => c.Key == "m__r").MatrixColumnChoices.Should().Equal("a", "b", "c", "d");
    }

    private static string?[] BookOrder(string codebook)
    {
        using var book = JsonDocument.Parse(codebook);
        return [.. book.RootElement.GetProperty("questions").GetProperty("m").GetProperty(SurveyJsPropertyNames.Columns)
            .EnumerateArray().OrderBy(c => c.GetProperty("id").GetInt32()).Select(c => c.GetProperty("value").GetString())];
    }

    private static int? Flatten(FormSchemaCompileResult compiled, string answer)
    {
        using var submission = JsonDocument.Parse(JsonSerializer.Serialize(new { m = new { r = answer } }));
        var cells = FlattenedSubmissionFlattener.Flatten(
            submission.RootElement, compiled.FlatteningMap, ChoiceCatalogs.Read(compiled.CodebookJson, true));
        return cells["m__r"]?.GetInt32();
    }
}
