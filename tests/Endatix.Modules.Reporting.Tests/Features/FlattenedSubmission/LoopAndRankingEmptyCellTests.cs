using System.Text.Json;
using Endatix.Modules.Reporting.Features.FlattenedSubmission;
using Endatix.Modules.Reporting.Features.FormSchema.Choices;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using static Endatix.Modules.Reporting.Tests.Features.FlattenedSubmission.CopiedChoiceVisibilityTests;

namespace Endatix.Modules.Reporting.Tests.Features.FlattenedSubmission;

/// <summary>
/// A loop item the respondent did not have, and a ranking they did not answer, export as empty cells, not as 0.
/// </summary>
public sealed class LoopAndRankingEmptyCellTests
{
    private const string BRANDS = """{"type":"checkbox","name":"brands","choices":["1","2"]}""";

    private static string Loop(string template) =>
        $$"""{"type":"paneldynamic","name":"brandLoop","loopSource":["brands"],"templateElements":[{{template}}]}""";

    [Fact]
    public void Flatten_CheckboxInALoopItemTheRespondentDidNotHave_LeavesEveryCellEmpty()
    {
        // Arrange
        var definition = Survey(BRANDS, Loop("""{"type":"checkbox","name":"traits","choices":["a","b"]}"""));

        // Act
        var flattened = Flatten(definition, """{"brands":["1"],"brandLoop":[{"itemValue":"1","traits":["a"]}]}""");

        // Assert
        Cell(flattened, "brandLoop__1__traits__a").Should().Be("1");
        Cell(flattened, "brandLoop__1__traits__b").Should().Be("0");
        Cell(flattened, "brandLoop__2__traits__a").Should().BeNull();
        Cell(flattened, "brandLoop__2__traits__b").Should().BeNull();
    }

    [Fact]
    public void Flatten_CopyInALoop_ReadsItsSourceInTheSameLoopItem()
    {
        // Arrange
        var definition = Survey(
            BRANDS,
            Loop("""
                 {"type":"checkbox","name":"traitPool","choices":["a","b","c"]},
                 {"type":"checkbox","name":"traits","choicesFromQuestion":"traitPool","choicesFromQuestionMode":"selected"}
                 """));

        // Act
        var flattened = Flatten(
            definition,
            """{"brands":["1","2"],"brandLoop":[{"itemValue":"1","traitPool":["a","b"],"traits":["a"]},{"itemValue":"2","traits":["c"]}]}""");

        // Assert
        Cell(flattened, "brandLoop__1__traits__b").Should().Be("0");
        Cell(flattened, "brandLoop__1__traits__c").Should().BeNull();
        Cell(flattened, "brandLoop__2__traits__a").Should().BeNull();
        Cell(flattened, "brandLoop__2__traits__c").Should().Be("1");
    }

    [Fact]
    public void Flatten_CopyWhoseSourceNameIsUsedAtTheRootAndInTheLoop_WritesOnlyThePickedChoice()
    {
        // Arrange
        var definition = Survey(
            BRANDS,
            """{"type":"checkbox","name":"stores","choices":["1","2","3"]}""",
            Loop("""
                 {"type":"checkbox","name":"stores","choices":["1"]},
                 {"type":"checkbox","name":"pick","choicesFromQuestion":"stores"}
                 """));

        // Act
        var flattened = Flatten(
            definition,
            """{"brands":["1"],"stores":["1","2","3"],"brandLoop":[{"itemValue":"1","stores":["1"],"pick":["1"]}]}""");

        // Assert
        Cell(flattened, "brandLoop__1__pick__1").Should().Be("1");
        Cell(flattened, "brandLoop__1__pick__2").Should().BeNull();
        Cell(flattened, "brandLoop__1__pick__3").Should().BeNull();
    }

    [Fact]
    public void Flatten_CopyInALoop_ReadsASourceOutsideTheLoop()
    {
        // Arrange
        var definition = Survey(
            BRANDS,
            """{"type":"checkbox","name":"stores","choices":["a","b","c"]}""",
            Loop("""{"type":"checkbox","name":"usedAt","choicesFromQuestion":"stores","choicesFromQuestionMode":"selected"}"""));

        // Act
        var flattened = Flatten(
            definition,
            """{"brands":["1"],"stores":["a","b"],"brandLoop":[{"itemValue":"1","usedAt":["b"]}]}""");

        // Assert
        Cell(flattened, "brandLoop__1__usedAt__a").Should().Be("0");
        Cell(flattened, "brandLoop__1__usedAt__b").Should().Be("1");
        Cell(flattened, "brandLoop__1__usedAt__c").Should().BeNull();
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"rank":[]}""")]
    [InlineData("""{"rank":"x"}""")]
    public void Flatten_UnansweredRanking_LeavesEveryCellEmpty(string submission)
    {
        // Arrange
        var definition = Survey("""{"type":"ranking","name":"rank","choices":["x","y"]}""");

        // Act
        var flattened = Flatten(definition, submission);

        // Assert
        Cell(flattened, "rank__x").Should().BeNull();
        Cell(flattened, "rank__y").Should().BeNull();
    }

    [Fact]
    public void Flatten_AnsweredRanking_WritesEachRankAndZeroForAnUnrankedChoice()
    {
        // Arrange
        var definition = Survey("""{"type":"ranking","name":"rank","choices":["x","y","z"]}""");

        // Act
        var flattened = Flatten(definition, """{"rank":["z","x"]}""");

        // Assert
        Cell(flattened, "rank__x").Should().Be("2");
        Cell(flattened, "rank__y").Should().Be("0");
        Cell(flattened, "rank__z").Should().Be("1");
    }

    private const string RANKING_BY_BRAND =
        """{"type":"ranking","name":"rank","valuePropertyName":"brand","choices":["alpha","beta","gamma"]}""";

    // Without one submitted question for the ranking (no submitted definition, or one that uses its name twice) the
    // flatten reads an object item only under "value", so a valuePropertyName ranking reads 0 for every choice.
    public static TheoryData<string?, string, string, string, string> RankingsWithoutASubmittedQuestion => new()
    {
        { null, """{"rank":[{"value":"gamma"},{"value":"alpha"},{"value":"beta"}]}""", "2", "3", "1" },
        { null, """{"rank":[{"brand":"gamma"},{"brand":"alpha"},{"brand":"beta"}]}""", "0", "0", "0" },
        { Survey(RANKING_BY_BRAND, RANKING_BY_BRAND), """{"rank":[{"brand":"gamma"},{"brand":"alpha"},{"brand":"beta"}]}""", "0", "0", "0" },
    };

    [Theory]
    [MemberData(nameof(RankingsWithoutASubmittedQuestion))]
    public void Flatten_RankingWithoutASubmittedQuestion_ReadsObjectItemsOnlyUnderValue(
        string? submittedDefinition,
        string submission,
        string alpha,
        string beta,
        string gamma)
    {
        // Arrange
        var compiled = new FormSchemaCompiler().CompilePersisted(Survey(RANKING_BY_BRAND));
        var choices = ChoiceCatalogs.Read(compiled.CodebookJson, submittedDefinitionJson: submittedDefinition);

        // Act
        var flattened = FlattenedSubmissionFlattener.Flatten(Json(submission), compiled.FlatteningMap, choices);

        // Assert
        Cell(flattened, "rank__alpha").Should().Be(alpha);
        Cell(flattened, "rank__beta").Should().Be(beta);
        Cell(flattened, "rank__gamma").Should().Be(gamma);
    }

    [Fact]
    public void Flatten_AnsweredRankingThatCopiesItsChoices_LeavesAnUnrankedChoiceEmpty()
    {
        // Arrange
        var definition = Survey(
            """{"type":"checkbox","name":"stores","choices":["x","y","z"]}""",
            """{"type":"ranking","name":"rank","choicesFromQuestion":"stores","choicesFromQuestionMode":"selected"}""");

        // Act
        var flattened = Flatten(definition, """{"stores":["x","z"],"rank":["z"]}""");

        // Assert
        Cell(flattened, "rank__x").Should().BeNull();
        Cell(flattened, "rank__y").Should().BeNull();
        Cell(flattened, "rank__z").Should().Be("1");
    }

    [Fact]
    public void Flatten_RankingMadeInlineByAMergeCompile_KeepsAnUnrankedChoiceEmpty()
    {
        // Arrange
        var compiler = new FormSchemaCompiler();
        var first = compiler.CompilePersisted(Survey(
            """{"type":"checkbox","name":"stores","choices":["x","y"]}""",
            """{"type":"ranking","name":"rank","choicesFromQuestion":"stores","choicesFromQuestionMode":"selected"}"""));
        var merged = compiler.CompilePersisted(
            Survey(
                """{"type":"checkbox","name":"stores","choices":["x","y"]}""",
                """{"type":"ranking","name":"rank","choices":["x","y"]}"""),
            first.FlatteningMapJson,
            first.CodebookJson,
            FormSchemaCompileMode.Merge);

        // Act
        var flattened = FlattenedSubmissionFlattener.Flatten(
            JsonDocument.Parse("""{"stores":["x"],"rank":["x"]}""").RootElement,
            merged.FlatteningMap,
            ChoiceCatalogs.Read(merged.CodebookJson));

        // Assert
        Cell(flattened, "rank__x").Should().Be("1");
        Cell(flattened, "rank__y").Should().BeNull();
    }

    [Fact]
    public void Flatten_CopyWhoseSourceNameIsUsedInTwoLoops_WritesOnlyThePickedChoice()
    {
        // Arrange
        var definition = Survey(
            BRANDS,
            Loop("""
                 {"type":"checkbox","name":"stores","choices":["1","2","3"]},
                 {"type":"checkbox","name":"pick","choicesFromQuestion":"stores","choicesFromQuestionMode":"selected"}
                 """),
            """{"type":"paneldynamic","name":"otherLoop","loopSource":["brands"],"templateElements":[{"type":"checkbox","name":"stores","choices":["1","2","3"]}]}""");

        // Act
        var flattened = Flatten(
            definition,
            """{"brands":["1"],"brandLoop":[{"itemValue":"1","stores":["1","2"],"pick":["1"]}],"otherLoop":[{"itemValue":"1","stores":["3"]}]}""");

        // Assert
        Cell(flattened, "brandLoop__1__pick__1").Should().Be("1");
        Cell(flattened, "brandLoop__1__pick__2").Should().BeNull();
        Cell(flattened, "brandLoop__1__pick__3").Should().BeNull();
    }

    [Fact]
    public void Flatten_CopyWhoseSourceNameIsUsedInALoopAndTheLoopInsideIt_WritesOnlyThePickedChoice()
    {
        // Arrange
        var definition = Survey(
            BRANDS,
            Loop("""
                 {"type":"checkbox","name":"stores","choices":["1","2","3"]},
                 {"type":"paneldynamic","name":"innerLoop","loopSource":["brands"],"templateElements":[{"type":"checkbox","name":"stores","choices":["1","2","3"]}]},
                 {"type":"checkbox","name":"pick","choicesFromQuestion":"stores","choicesFromQuestionMode":"selected"}
                 """));

        // Act
        var flattened = Flatten(
            definition,
            """{"brands":["1"],"brandLoop":[{"itemValue":"1","stores":["1","2"],"pick":["1"],"innerLoop":[{"itemValue":"1","stores":["3"]}]}]}""");

        // Assert
        Cell(flattened, "brandLoop__1__pick__1").Should().Be("1");
        Cell(flattened, "brandLoop__1__pick__2").Should().BeNull();
        Cell(flattened, "brandLoop__1__pick__3").Should().BeNull();
    }
}
