using System.Text;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using FluentAssertions;

namespace Endatix.Core.Tests.Entities;

public sealed class DraftSnapshotTests
{
    [Fact]
    public void SnapshotIdleJournalTail_ExactDayWithJournalTail_AppendsOneSystemSnapshot()
    {
        // Arrange
        var draft = NewDraft();
        var edit = DateTime.UnixEpoch;
        draft.Append(Batch(2, """{"a":1}"""), DraftWrite.System(edit), 0);
        var hash = draft.ContentHash;
        var due = edit.AddDays(1);

        // Act
        var early = draft.SnapshotIdleJournalTail(due.AddTicks(-1));
        var snapshot = draft.SnapshotIdleJournalTail(due);

        // Assert
        early.Should().BeNull();
        snapshot!.Version.Should().Be(4);
        snapshot.Kind.Should().Be("snapshot");
        snapshot.Payload.Should().Be("""{"a":1}""");
        snapshot.ContentHash.Should().Be(hash);
        snapshot.Actor.Kind.Should().Be("system");
        snapshot.Actor.UserId.Should().BeNull();
        snapshot.Channel.Should().Be("system");
        snapshot.Reason.Should().Be("idle");
        snapshot.CreatedAt.Should().Be(due);
        draft.Version.Should().Be(4);
        draft.ModifiedAt.Should().Be(due);
        draft.SnapshotIdleJournalTail(due.AddDays(1).AddTicks(-1)).Should().BeNull();
    }

    [Fact]
    public void SnapshotIdleJournalTail_NeverPersisted_TakesNoSnapshot()
    {
        // Arrange
        var draft = NewDraft();

        // Act
        var snapshot = draft.SnapshotIdleJournalTail(DateTime.UtcNow);

        // Assert
        snapshot.Should().BeNull();
        draft.Version.Should().Be(0);
    }

    [Fact]
    public void Append_RecordWithInvalidUnicode_CannotEnterTheTextBackedJournal()
    {
        // Arrange
        var draft = NewDraft();
        var batch = Batch(1, "{}") with { Records = ["""{"value":"\uD800"}"""] };

        // Act
        var result = draft.Append(batch, DraftWrite.System(DateTime.UtcNow), 0);

        // Assert
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().ContainSingle().Which.Identifier.Should().Be("records");
        draft.Version.Should().Be(0);
    }

    [Fact]
    public void Append_EmptyBatchOnPersistedDraft_LeavesTheSurveyAndVersionUnchanged()
    {
        // Arrange
        var draft = NewDraft();
        var write = DraftWrite.System(DateTime.UtcNow);
        var seeded = draft.Append(Batch(1, """{"saved":true}"""), write, 0).Value;
        var version = draft.Version;

        // Act
        var result = draft.Append(Batch(0, """{"lost":true}"""), write, seeded[0].Version);

        // Assert
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().ContainSingle().Which.Identifier.Should().Be("records");
        draft.Version.Should().Be(version);
        draft.JsonData.Should().Be("""{"saved":true}""");
    }

    [Fact]
    public void Append_UnpairedUtf16CodeUnitInSnapshot_ReturnsValidationBeforeSeeding()
    {
        // Arrange
        var draft = NewDraft();
        var batch = Batch(201, "{}") with { Snapshots = [new(200, "{\"title\":\"\uD800\"}")] };

        // Act
        var result = draft.Append(batch, DraftWrite.System(DateTime.UtcNow), 0);

        // Assert
        result.Status.Should().Be(ResultStatus.Invalid);
        draft.Version.Should().Be(0);
    }

    [Fact]
    public void Append_ValidSurrogatePairAndLiteralEscape_PreservesTheSnapshotDocument()
    {
        // Arrange
        const string json = """{"\uD83D\uDE03":["\\uD800","\uD83D\uDE03"]}""";
        var batch = Batch(201, "{}") with { Snapshots = [new(200, json)] };
        var draft = NewDraft();

        // Act
        var result = draft.Append(batch, DraftWrite.System(DateTime.UtcNow), 0);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().ContainSingle(row => row.Reason == "periodic").Which.Payload.Should().Be(json);
    }

    [Theory]
    [InlineData("400,200", "{}")]
    [InlineData("200,200", "{}")]
    [InlineData("200,400,401", "{}")]
    [InlineData("199,400", "{}")]
    [InlineData("0,200,400", "{}")]
    [InlineData("200,402", "{}")]
    [InlineData("200,400", "[]")]
    [InlineData("200,400", "{")]
    [InlineData("200,400", """{"a":1,"a":2}""")]
    public void Append_InvalidInteriorSnapshots_LeavesTheHeadAndVersionUntouched(string offsets, string lastJson)
    {
        // Arrange
        var draft = NewDraft();
        var snapshots = offsets.Split(',').Select(value => new DraftSnapshot(int.Parse(value), "{}")).ToArray();
        snapshots[^1] = snapshots[^1] with { JsonData = lastJson };
        var batch = Batch(401, """{"title":"changed"}""") with { Snapshots = snapshots };

        // Act
        var result = draft.Append(batch, DraftWrite.System(DateTime.UtcNow), 0);

        // Assert
        result.Status.Should().Be(ResultStatus.Invalid);
        result.ValidationErrors.Should().ContainSingle().Which.Identifier.Should().Be("snapshots");
        draft.Version.Should().Be(0);
        draft.JsonData.Should().Be("{}");
        draft.ModifiedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(500_000, 200)]
    [InlineData(500_001, 100)]
    public void Append_TerminalSurveyByteLength_SelectsTheIntervalForTheEntireBatch(int byteLength, int interval)
    {
        // Arrange
        var json = "{\"s\":\"" + new string('é', 249_996) + new string('x', byteLength - 500_000) + "\"}";
        Encoding.UTF8.GetByteCount(json).Should().Be(byteLength);
        var draft = NewDraft();
        var batch = Batch(2 * interval, json) with { Snapshots = [new(interval, """{"step":1}""")] };

        // Act
        var rows = draft.Append(batch, DraftWrite.System(DateTime.UtcNow), 0).Value;

        // Assert
        var periodic = rows.Where(row => row.Reason == "periodic").ToArray();
        periodic.Select(row => row.Version).Should().Equal(interval + 2, (2 * interval) + 3);
        periodic.Select(row => row.Payload).Should().Equal("""{"step":1}""", json);
        periodic[0].ContentHash.Should().NotBe(periodic[1].ContentHash);
        periodic[1].ContentHash.Should().Be(draft.ContentHash);
        draft.JsonData.Should().Be(json);
    }

    [Fact]
    public void Append_LargeSurveyFollowingLongSmallTail_SnapshotsTheKnownHeadBeforeTheFirstEmission()
    {
        // Arrange
        var draft = NewDraft();
        var write = DraftWrite.System(DateTime.UtcNow);
        var previous = draft.Append(Batch(150, """{"small":true}"""), write, 0).Value;
        var large = Batch(101, $$"""{"s":"{{new string('x', 500_000)}}"}""") with
        {
            Snapshots = [new(100, """{"boundary":100}""")]
        };

        // Act
        var rows = draft.Append(large, write, previous[0].Version).Value;

        // Assert
        rows[0].Reason.Should().Be("periodic");
        rows[0].Payload.Should().Be("""{"small":true}""");
        rows[101].Payload.Should().Be("""{"boundary":100}""");
        rows[^1].Kind.Should().Be("journal");
        draft.JsonData.Should().Be(large.JsonData);
    }

    private static FormDraft NewDraft() => FormDraft.For(1, 42, "{}");

    private static DraftJournalBatch Batch(int count, string json) =>
        new("session", Enumerable.Repeat("{}", count).ToArray(), json, new string('f', 64));
}
