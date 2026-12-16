using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.Versioning;
using FluentAssertions;

namespace Endatix.Core.Tests.Entities;

public sealed class FormDraftTests
{
    [Theory]
    [InlineData("clientSessionId")]
    [InlineData("contentHash")]
    public void Append_InvalidMetadata_LeavesUnsavedDraftUnchanged(string field)
    {
        // Arrange
        var draft = FormDraft.For(1, 42, "{}");
        var hash = new string('f', 64);
        var batch = new DraftJournalBatch(field == "clientSessionId" ? "a\0b" : "session",
            ["{}"], "{}", field == "contentHash" ? hash + "\n" : hash);

        // Act
        var result = draft.Append(batch, DraftWrite.System(DateTime.UtcNow), 0);

        // Assert
        result.ValidationErrors.Should().ContainSingle(error => error.Identifier == field);
        draft.Version.Should().Be(0);
    }

    [Fact]
    public void EditorSessionIdError_UnpairedSurrogate_RefusesUnstorableLabel()
    {
        // Arrange
        var unpaired = new string('\uD800', 1);

        // Act
        var error = DraftJournalBatch.EditorSessionIdError(unpaired);

        // Assert
        error.Should().NotBeNull();
    }

    [Fact]
    public void Label_LengthLimit_StoresTheFullTitleOrRejectsIt()
    {
        // Arrange
        var title = new string('a', 100);

        // Act
        var row = new FormDraftOperation { Label = title };
        var tooLong = () => new FormDraftOperation { Label = title + "x" };

        // Assert
        row.Label.Should().Be(title);
        tooLong.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(64, 200)]
    [InlineData(500_001, 100)]
    public void Append_CrossingSnapshotInterval_AddsOneSnapshotOfTheBatchHead(int titleLength, int interval)
    {
        // Arrange
        var json = $$"""{"title":"{{new string('a', titleLength)}}"}""";
        var draft = FormDraft.For(1, 42, "{}");
        var write = DraftWrite.System(DateTime.UtcNow);
        var batch = new DraftJournalBatch("session", Enumerable.Repeat("{}", interval - 1).ToArray(), json, new string('f', 64));
        var first = draft.Append(batch, write, 0).Value;
        first.Should().ContainSingle(row => row.Kind == "snapshot" && row.Reason == "seed");
        first.Should().NotContain(row => row.Reason == "periodic");

        // Act
        var next = draft.Append(batch with { Records = ["{}"] }, write, first[0].Version).Value;

        // Assert
        next.Should().HaveCount(2);
        next[0].ContentHash.Should().Be(batch.ContentHash);
        next[1].Reason.Should().Be("periodic");
        next[1].Payload.Should().Be(json);
        next[1].Version.Should().Be(draft.Version);
        next[1].ContentHash.Should().Be(draft.ContentHash);
    }
    [Fact]
    public void Replace_EquivalentJson_LeavesTheDraftUnsaved()
    {
        // Arrange
        var form = Form.Create(42, new FormCreateArgs(1, "Survey"));
        var draft = FormDraft.For(form.TenantId, form.Id, """{"title":"Survey","pages":[]}""");

        // Act
        var rows = draft.Replace("""{"pages": [], "title":"Survey"}""", DraftWrite.System(DateTime.UtcNow));

        // Assert
        rows.Should().BeEmpty();
        draft.Version.Should().Be(0);
        draft.JsonData.Should().Be("""{"title":"Survey","pages":[]}""");
    }

    private static readonly string _deepLegacyJson = """{"legacy":""" + new string('[', 70) + "0" + new string(']', 70) + "}";

    [Fact]
    public void For_LiveJsonPastTheParserDepth_ProjectsTheStoredTextWithItsRawHash()
    {
        // Act
        var draft = FormDraft.For(1, 42, _deepLegacyJson);

        // Assert
        draft.Version.Should().Be(0);
        draft.JsonData.Should().Be(_deepLegacyJson);
        draft.ContentHash.Should().Be(CanonicalContentHash.Of(_deepLegacyJson));
    }

    [Fact]
    public void Discard_LiveJsonPastTheParserDepth_SnapshotsTheLiveText()
    {
        // Arrange
        var draft = FormDraft.For(1, 42, "{}");

        // Act
        var rows = draft.Discard(_deepLegacyJson, DraftWrite.System(DateTime.UtcNow));

        // Assert
        rows.Last().Reason.Should().Be("discard");
        rows.Last().Payload.Should().Be(_deepLegacyJson);
        FormDraft.HasUnpublishedChanges(draft.ContentHash, null, _deepLegacyJson).Should().BeFalse();
    }

    [Fact]
    public void From_LiveDefinition_CarriesTheTokenTheDiscardGuardCompares()
    {
        // Arrange
        var draft = FormDraft.For(1, 42, "{}");
        var live = new DraftLive(7, null, _deepLegacyJson);

        // Act
        var response = DraftResponse.From(draft, live, DraftHistory.None);

        // Assert
        response.LiveTargetToken.Should().NotBeNull().And.Be(FormDraft.LiveTargetFor(1, 42, 7, _deepLegacyJson));
        DraftResponse.From(draft, live with { ActiveDefinitionId = null }, DraftHistory.None).LiveTargetToken.Should().BeNull();
    }
}
