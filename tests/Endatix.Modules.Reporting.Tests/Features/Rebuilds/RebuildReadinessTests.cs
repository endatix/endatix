using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.Rebuilds;

namespace Endatix.Modules.Reporting.Tests.Features.Rebuilds;

public sealed class RebuildReadinessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RebuildTestDb _store = new();

    [Fact]
    public void Of_WhenNoScopeWasWalked_IsComplete()
    {
        // Act
        var readiness = RebuildReadiness.Of([]);

        // Assert
        readiness.Should().Be(new RebuildReadiness(RebuildReadiness.Complete));
    }

    [Fact]
    public void Of_WhenARebuildIsUnfinished_IsRunningAndNamesIt()
    {
        // Arrange
        var running = WithId(RebuildTestDb.New(), 2);

        // Act
        var readiness = RebuildReadiness.Of([WithId(RebuildTestDb.Completed(), 1), running]);

        // Assert
        readiness.State.Should().Be(RebuildReadiness.Running);
        readiness.RebuildId.Should().Be(2);
        readiness.Processed.Should().Be(0);
    }

    [Fact]
    public void Of_WhenEveryLatestCompleted_IsComplete()
    {
        // Act
        var readiness = RebuildReadiness.Of([WithId(RebuildTestDb.Completed(), 1)]);

        // Assert
        readiness.State.Should().Be(RebuildReadiness.Complete);
    }

    [Fact]
    public void Of_WhenTheLatestStopped_IsIncompleteAndResumable()
    {
        // Arrange
        var stopped = WithId(RebuildTestDb.Stopped(), 2);

        // Act
        var readiness = RebuildReadiness.Of([WithId(RebuildTestDb.Completed([ReportingRebuildScopes.Completed]), 1), stopped]);

        // Assert
        readiness.State.Should().Be(RebuildReadiness.Incomplete);
        readiness.RebuildId.Should().Be(2);
        readiness.FailureReason.Should().Be(ReportingRebuildFailure.Stopped);
        readiness.Failed.Should().Be(0);
        readiness.Resumable.Should().BeTrue();
    }

    [Fact]
    public void Of_WhenAnOlderScopeStoppedAndANewerOneCompleted_IsIncompleteButNotResumable()
    {
        // Arrange
        var stopped = WithId(RebuildTestDb.Stopped(), 1);
        var newer = WithId(RebuildTestDb.Completed([ReportingRebuildScopes.Completed]), 2);

        // Act
        var readiness = RebuildReadiness.Of([stopped, newer]);

        // Assert
        readiness.State.Should().Be(RebuildReadiness.Incomplete);
        readiness.RebuildId.Should().Be(1);
        readiness.Resumable.Should().BeFalse();
    }

    [Fact]
    public void ViewOf_CopiesTheRebuild()
    {
        // Arrange
        var at = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        var rebuild = WithId(RebuildTestDb.New(replace: true, userId: 7), 5);
        rebuild.BeginRunning(at);
        rebuild.RecordPage(new RebuildPage(3, 1, [11], 40), at);

        // Act
        var view = RebuildView.Of(rebuild);

        // Assert
        view.RebuildId.Should().Be(5);
        view.FormId.Should().Be(RebuildTestDb.FORM_ID);
        view.Mode.Should().BeEquivalentTo(new RebuildModeView(true, true, ReportingRebuildScopes.All));
        view.Status.Should().Be(ReportingRebuildStatus.Running);
        view.FailureReason.Should().BeNull();
        view.Progress.Should().Be(new RebuildProgressView(ReportingRebuildScopes.Completed, 3, 1, 1));
        view.TraceId.Should().BeNull();
        view.Resumable.Should().BeFalse();
        view.ProgressAt.Should().Be(at);
        view.FinishedAt.Should().BeNull();
    }

    [Fact]
    public void InProgressConflict_WhenARebuildIsUnfinished_NamesIt()
    {
        // Act
        var result = RebuildQueries.InProgressConflict<RebuildView>(WithId(RebuildTestDb.New(), 12));

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Existing.Should().Be(new ExistingResource(RebuildQueries.InProgressCode, "rebuildId", "12"));
    }

    [Fact]
    public void InProgressConflict_WhenItFinishedMeanwhile_NamesNoId()
    {
        // Act
        var result = RebuildQueries.InProgressConflict<RebuildView>(null);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Existing.Should().Be(new ExistingResource(RebuildQueries.InProgressCode, "rebuildId", string.Empty));
    }

    [Fact]
    public async Task LatestPerScopeAsync_ListsTheLatestOfEachScopeOnce()
    {
        // Arrange
        await _store.AddAsync(RebuildTestDb.Completed(), Ct);
        var incomplete = await _store.AddAsync(RebuildTestDb.Completed([ReportingRebuildScopes.Incomplete]), Ct);
        var completed = await _store.AddAsync(RebuildTestDb.Completed([ReportingRebuildScopes.Completed]), Ct);
        await _store.AddAsync(RebuildTestDb.Completed(formId: RebuildTestDb.FORM_ID + 1), Ct);
        await _store.AddAsync(RebuildTestDb.Completed(tenantId: RebuildTestDb.OTHER_TENANT_ID), Ct);
        await using var db = _store.Open();

        // Act
        var latest = await db.LatestPerScopeAsync(new RebuildForm(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID), Ct);

        // Assert
        latest.Select(rebuild => rebuild.Id).Should().Equal(completed.Id, incomplete.Id);
    }

    [Fact]
    public async Task LatestPerScopeAsync_WhenOneRebuildWalkedBoth_ListsItOnce()
    {
        // Arrange
        var both = await _store.AddAsync(RebuildTestDb.New(), Ct);
        await using var db = _store.Open();

        // Act
        var latest = await db.LatestPerScopeAsync(new RebuildForm(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID), Ct);

        // Assert
        latest.Select(rebuild => rebuild.Id).Should().Equal(both.Id);
    }

    [Fact]
    public async Task UnfinishedAsync_ReturnsOnlyAnUnfinishedRebuild()
    {
        // Arrange
        await _store.AddAsync(RebuildTestDb.Completed(), Ct);
        await _store.AddAsync(RebuildTestDb.New(tenantId: RebuildTestDb.OTHER_TENANT_ID), Ct);
        await using var db = _store.Open();
        var form = new RebuildForm(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID);

        // Act
        var none = await db.UnfinishedAsync(form, Ct);
        var queued = await _store.AddAsync(RebuildTestDb.New(), Ct);
        var found = await db.UnfinishedAsync(form, Ct);

        // Assert
        none.Should().BeNull();
        found!.Id.Should().Be(queued.Id);
    }

    private static ReportingRebuild WithId(ReportingRebuild rebuild, long id)
    {
        rebuild.Id = id;
        return rebuild;
    }
}
