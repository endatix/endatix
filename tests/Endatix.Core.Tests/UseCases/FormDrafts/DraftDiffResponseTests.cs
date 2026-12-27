using System.Text.Json;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.Versioning;
using FluentAssertions;

namespace Endatix.Core.Tests.UseCases.FormDrafts;

public sealed class DraftDiffResponseTests
{
    private const long TENANT = 1;
    private const long FORM = 42;
    private const long ACTIVE = 7;
    private const string LIVE = """{ "title": "Live", "pages": [] }""";

    [Fact]
    public void From_NothingLive_HasNoNumberNoChangesAndNoLiveTarget()
    {
        // Arrange
        var head = Edited("""{"title":"Draft"}""");
        var live = new DraftLive(null, null, FormDefinitionDefaults.Json);

        // Act
        var response = DraftDiffResponse.From(new DraftComparison(head, live));

        // Assert
        response.PublishedNumber.Should().BeNull();
        response.Changes.Should().BeEmpty();
        response.PublishedJson.Should().BeNull();
        response.DraftJson.Should().BeNull();
        response.LiveTargetToken.Should().BeNull();
        response.Version.Should().Be(head.Version);
    }

    /// <summary>A form that was never published has the definition it was created with, and nothing to compare the draft with.</summary>
    [Fact]
    public void From_NeverPublished_HasNoNumberAndNoChangesButKeepsTheLiveTarget()
    {
        // Arrange
        var head = Edited("""{"title":"Draft"}""");
        var live = new DraftLive(ACTIVE, null, LIVE);

        // Act
        var response = DraftDiffResponse.From(new DraftComparison(head, live));

        // Assert
        response.PublishedNumber.Should().BeNull();
        response.Changes.Should().BeEmpty();
        response.PublishedJson.Should().BeNull();
        response.LiveTargetToken.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void From_ProjectedHead_HasNoChangesAndTheDraftReadsBaselineToken()
    {
        // Arrange
        var head = FormDraft.For(TENANT, FORM, LIVE);
        var live = new DraftLive(ACTIVE, 3, LIVE);

        // Act
        var response = DraftDiffResponse.From(new DraftComparison(head, live));

        // Assert
        response.Version.Should().Be(0);
        response.PublishedNumber.Should().Be(3);
        response.Changes.Should().BeEmpty();
        response.PublishedJson.Should().BeNull();
        response.BaselineToken.Should().Be(head.BaselineFor(ACTIVE)).And.NotBeNull();
        response.LiveTargetToken.Should().Be(FormDraft.LiveTargetFor(TENANT, FORM, ACTIVE, LIVE)).And.NotBeNull();
    }

    [Fact]
    public void From_EditedDraft_ReturnsChangesFromLiveToDraftWithBothCanonicalTexts()
    {
        // Arrange
        var head = Edited("""{"title":"Edited","pages":[]}""");
        var live = new DraftLive(ACTIVE, 1, LIVE);

        // Act
        var response = DraftDiffResponse.From(new DraftComparison(head, live));

        // Assert
        var change = response.Changes.Should().ContainSingle().Which;
        change.Kind.Should().Be("changed");
        change.Path.Should().Be("/title");
        change.Before!.Value.GetString().Should().Be("Live");
        change.After!.Value.GetString().Should().Be("Edited");
        response.PublishedJson.Should().Be("""{"pages":[],"title":"Live"}""");
        response.DraftJson.Should().Be("""{"pages":[],"title":"Edited"}""");
        response.BaselineToken.Should().BeNull();
    }

    [Fact]
    public void From_EquivalentTextWithDifferentFormatting_HasNoChanges()
    {
        // Arrange
        var head = Edited("""{"pages":[],"title":"Live"}""");
        var live = new DraftLive(ACTIVE, 1, LIVE);

        // Act
        var response = DraftDiffResponse.From(new DraftComparison(head, live));

        // Assert
        response.Changes.Should().BeEmpty();
        response.PublishedJson.Should().BeNull();
        response.DraftJson.Should().BeNull();
    }

    [Fact]
    public void From_LegacyLiveTheParserRefuses_ComparesTheStoredTexts()
    {
        // Arrange: nesting past the parser's depth limit, as an older writer could store.
        var deep = new string('[', 70) + new string(']', 70);
        var projected = FormDraft.For(TENANT, FORM, deep);
        var edited = Edited("""{"title":"Fixed"}""");
        var live = new DraftLive(ACTIVE, 1, deep);

        // Act
        var unchanged = DraftDiffResponse.From(new DraftComparison(projected, live));
        var changed = DraftDiffResponse.From(new DraftComparison(edited, live));

        // Assert
        unchanged.Changes.Should().BeEmpty();
        unchanged.PublishedJson.Should().BeNull();
        var root = changed.Changes.Should().ContainSingle().Which;
        root.Should().Be(new Core.Versioning.SurveyChange("changed", ""));
        changed.PublishedJson.Should().Be(deep);
        changed.DraftJson.Should().Be("""{"title":"Fixed"}""");
    }

    [Fact]
    public void From_DraftTheParserRefuses_ComparesTheStoredTexts()
    {
        // Arrange: the live survey parses; the draft nests past the parser's depth limit.
        var deep = new string('[', 70) + new string(']', 70);
        var head = FormDraft.For(TENANT, FORM, deep);
        var live = new DraftLive(ACTIVE, 1, LIVE);

        // Act
        var response = DraftDiffResponse.From(new DraftComparison(head, live));

        // Assert
        var root = response.Changes.Should().ContainSingle().Which;
        root.Should().Be(new Core.Versioning.SurveyChange("changed", ""));
        response.PublishedJson.Should().Be(LIVE);
        response.DraftJson.Should().Be(deep);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void From_ChangeValueDeeperThanTheResponseCanWrite_ComparesTheCanonicalTexts(bool deepLive)
    {
        // Arrange: 64 levels, the parser's limit; the response envelope adds three above the value.
        var deep = Nested(63);
        var head = Edited(deepLive ? LIVE : deep);
        var live = new DraftLive(ACTIVE, 1, deepLive ? deep : LIVE);

        // Act
        var response = DraftDiffResponse.From(new DraftComparison(head, live));
        var written = JsonSerializer.Serialize(response, JsonSerializerOptions.Web);

        // Assert
        response.Changes.Should().ContainSingle().Which.Should().Be(new SurveyChange("changed", ""));
        response.PublishedJson.Should().Be(CanonicalJson.Write(deepLive ? deep : LIVE));
        response.DraftJson.Should().Be(CanonicalJson.Write(deepLive ? LIVE : deep));
        written.Should().Contain("\"changes\":[{\"kind\":\"changed\",\"path\":\"\"");
    }

    [Fact]
    public void From_ChangeValueAtTheWritableDepth_KeepsTheChange()
    {
        // Arrange
        var head = Edited(Nested(61));
        var live = new DraftLive(ACTIVE, 1, LIVE);

        // Act
        var response = DraftDiffResponse.From(new DraftComparison(head, live));
        var written = JsonSerializer.Serialize(response, JsonSerializerOptions.Web);

        // Assert
        response.Changes.Should().ContainSingle().Which.Path.Should().Be("/deep");
        written.Should().Contain("\"path\":\"/deep\"");
    }

    [Theory]
    [InlineData("""{"title":"Live","pages":[],"x":null}""", LIVE, """{"kind":"removed","path":"/x","before":null}""")]
    [InlineData("""{"title":"Live","pages":[{"name":"a"}]}""", """{"title":"Live","pages":[{"name":"b"},{"name":"a"}]}""",
        """{"kind":"added","path":"/pages/name:b","after":{"name":"b"}}""")]
    [InlineData("""{"title":"Live","pages":[{"name":"a"},{"name":"b"}]}""", """{"title":"Live","pages":[{"name":"b"},{"name":"a"}]}""",
        """{"kind":"moved","path":"/pages/name:b","predecessorBefore":"name:a"}""")]
    public void From_Change_WritesSetFieldsIncludingJsonNullAndOmitsUnsetOnes(string published, string draft, string expected)
    {
        // Arrange
        var head = Edited(draft);
        var live = new DraftLive(ACTIVE, 1, published);

        // Act
        var response = DraftDiffResponse.From(new DraftComparison(head, live));
        using var written = JsonDocument.Parse(JsonSerializer.Serialize(response, JsonSerializerOptions.Web));

        // Assert
        written.RootElement.GetProperty("changes").EnumerateArray().Single().GetRawText().Should().Be(expected);
    }

    [Fact]
    public void From_WholeDocumentChange_WritesNoBeforeOrAfter()
    {
        // Arrange
        var deep = new string('[', 70) + new string(']', 70);
        var head = Edited("""{"title":"Fixed"}""");
        var live = new DraftLive(ACTIVE, 1, deep);

        // Act
        var response = DraftDiffResponse.From(new DraftComparison(head, live));
        using var written = JsonDocument.Parse(JsonSerializer.Serialize(response, JsonSerializerOptions.Web));

        // Assert
        written.RootElement.GetProperty("changes").EnumerateArray().Single().GetRawText().Should().Be("""{"kind":"changed","path":""}""");
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(1, true)]
    public void From_ChangeCountAgainstTheBudget_FallsBackOnlyPastIt(int maxChanges, bool whole)
    {
        // Arrange: two changes, /a and /b.
        var head = Edited("""{"title":"Live","pages":[],"a":1,"b":2}""");
        var live = new DraftLive(ACTIVE, 1, LIVE);

        // Act
        var response = DraftDiffResponse.From(new DraftComparison(head, live), new SurveyDiffBudget(maxChanges, 1_000));

        // Assert
        response.Changes.Select(change => change.Path).Should().Equal(whole ? [""] : ["/a", "/b"]);
        response.PublishedJson.Should().Be(CanonicalJson.Write(LIVE));
        response.DraftJson.Should().Be("""{"a":1,"b":2,"pages":[],"title":"Live"}""");
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(9, true)]
    public void From_PathCharactersAgainstTheBudget_FallsBackOnlyPastThem(int maxPathCharacters, bool whole)
    {
        // Arrange: one change whose path, /abcdefghi, has ten characters.
        var head = Edited("""{"title":"Live","pages":[],"abcdefghi":1}""");
        var live = new DraftLive(ACTIVE, 1, LIVE);

        // Act
        var response = DraftDiffResponse.From(new DraftComparison(head, live), new SurveyDiffBudget(1_000, maxPathCharacters));

        // Assert
        var change = response.Changes.Should().ContainSingle().Which;
        change.Should().Be(whole ? new SurveyChange("changed", "") : change with { Kind = "added", Path = "/abcdefghi" });
        response.DraftJson.Should().Be("""{"abcdefghi":1,"pages":[],"title":"Live"}""");
    }

    private static string Nested(int levels) =>
        """{"title":"Live","pages":[],"deep":""" + new string('[', levels) + new string(']', levels) + "}";

    private static FormDraft Edited(string json)
    {
        var head = FormDraft.For(TENANT, FORM, LIVE);
        head.Replace(json, DraftWrite.System(DateTime.UtcNow));
        return head;
    }
}
