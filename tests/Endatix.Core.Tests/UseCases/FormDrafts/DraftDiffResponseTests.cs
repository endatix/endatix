using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormDrafts;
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

    private static FormDraft Edited(string json)
    {
        var head = FormDraft.For(TENANT, FORM, LIVE);
        head.Replace(json, DraftWrite.System(DateTime.UtcNow));
        return head;
    }
}
