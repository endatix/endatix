using System.Text.Json.Nodes;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;

namespace Endatix.Modules.Reporting.Tests.Features.FormSchema;

/// <summary>
/// Schemas that 0.9.3 stored for a string-only radio matrix, merged by this version. These pin today's refusal while
/// the owner chooses between refusing and rebuilding the book from the stored row map (#1820 review 5, finding 1).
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

    [Theory]
    [InlineData("""["a","b","c"]""", """["a","c"]""", """["a","c"]""", false)]
    [InlineData("""["a","b","c"]""", """["a","c"]""", """["a","c"]""", true)]
    [InlineData("""["a","b","c"]""", """["a","c"]""", """["a","c","d"]""", false)]
    [InlineData("""["a","c"]""", """["a","b","c"]""", """["a","b","c"]""", false)]
    [InlineData("""["a","b"]""", """["b","a"]""", """["b","a"]""", false)]
    [InlineData("""["a","b","c"]""", """["a","x","c"]""", """["a","x","c"]""", false)]
    public void Merge_093BookAfterRemovalInsertOrReorder_RefusesPendingOwnerDecision(
        string first, string second, string next, bool unrelatedQuestion)
    {
        // Arrange
        var stored = StoredBy093(first, second);

        // Act
        var merge = () => new FormSchemaCompiler().CompilePersisted(
            Definition(next, unrelatedQuestion), stored.FlatteningMap, stored.Codebook);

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
}
