using Endatix.Modules.Reporting.Domain;

namespace Endatix.Modules.Reporting.Tests.Domain;

public sealed class ReportingRebuildTests
{
    private static readonly DateTime At = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Start_QueuesAtTheFirstScope_AndAReplaceForces()
    {
        // Act
        var rebuild = Start(replace: true, force: false, ReportingRebuildScopes.Incomplete, ReportingRebuildScopes.Completed);

        // Assert
        rebuild.Status.Should().Be(ReportingRebuildStatus.Queued);
        rebuild.Force.Should().BeTrue();
        rebuild.Scope.Should().Be(ReportingRebuildScopes.Incomplete);
        rebuild.ScopeList.Should().Equal(ReportingRebuildScopes.Incomplete, ReportingRebuildScopes.Completed);
        rebuild.Run.Should().Be(1);
    }

    [Theory]
    [InlineData]
    [InlineData("done")]
    [InlineData("completed", "completed")]
    public void Start_RefusesScopesThatAreNotOneOfEach(params string[] scopes)
    {
        // Act
        var start = () => Start(replace: false, force: false, scopes);

        // Assert
        start.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("incomplete")]
    public void Start_RefusesAReplaceThatWouldNotRebuildEveryScope(string scope)
    {
        // Act: the replace deletes every row of the form, so it must flatten every scope again.
        var start = () => Start(replace: true, force: true, scope);

        // Assert
        start.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void RecordRowsCleared_MakesAPrepareAReplaceOverEveryScope_WithoutForcingIt()
    {
        // Arrange
        var rebuild = Start(replace: false, force: false, ReportingRebuildScopes.Completed);

        // Act
        rebuild.RecordRowsCleared();

        // Assert: Force stays as asked, so whoever may start a Prepare may resume it.
        rebuild.Replace.Should().BeTrue();
        rebuild.Force.Should().BeFalse();
        rebuild.ScopeList.Should().Equal(ReportingRebuildScopes.All);
        rebuild.Scope.Should().Be(ReportingRebuildScopes.Completed);
    }

    [Fact]
    public void RecordRowsCleared_OnceTheRebuildStarted_Throws()
    {
        // Arrange
        var rebuild = Start(replace: false, force: false, ReportingRebuildScopes.Completed);
        rebuild.BeginRunning(At);

        // Act
        var record = rebuild.RecordRowsCleared;

        // Assert
        record.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Start_TakesOneScope_WhenItDoesNotReplace()
    {
        // Act
        var rebuild = Start(replace: false, force: true, ReportingRebuildScopes.Incomplete);

        // Assert
        rebuild.ScopeList.Should().Equal(ReportingRebuildScopes.Incomplete);
    }

    [Fact]
    public void RecordPage_AdvancesTheCursor_UntilTheScopesLastPage()
    {
        // Arrange
        var rebuild = Running();

        // Act
        var ended = rebuild.RecordPage(new RebuildPage(98, 1, [5], NextCursor: 100), At);
        var lastEnded = rebuild.RecordPage(new RebuildPage(10, 0, [], NextCursor: null), At);

        // Assert
        ended.Should().BeFalse();
        lastEnded.Should().BeTrue();
        rebuild.Cursor.Should().Be(100, "the last page keeps the cursor until its scope ends, so a crash redoes it");
        rebuild.Scope.Should().Be(ReportingRebuildScopes.Completed);
        (rebuild.Processed, rebuild.Skipped, rebuild.FailedCount).Should().Be((108, 1, 1));
        rebuild.PendingRetryIds.Should().Equal(5);
    }

    [Fact]
    public void EndScope_CountsRepairsAsProcessed_AndDeletionsAsSkipped_ThenMovesOn()
    {
        // Arrange
        var rebuild = Running();
        rebuild.RecordPage(new RebuildPage(7, 0, [1, 2, 3], NextCursor: null), At);

        // Act
        rebuild.EndScope(new RebuildRetry(Repaired: 1, Gone: 1, StillFailed: [3]), At);

        // Assert
        (rebuild.Processed, rebuild.Skipped, rebuild.FailedCount).Should().Be((8, 1, 1));
        rebuild.FailedSubmissionIds.Should().Equal(3);
        rebuild.PendingRetryIds.Should().BeEmpty();
        rebuild.Cursor.Should().BeNull();
        rebuild.Scope.Should().Be(ReportingRebuildScopes.Incomplete);
    }

    [Fact]
    public void Finish_Completes_WhenNothingStillFailed()
    {
        // Arrange
        var rebuild = Done(new RebuildPage(4, 0, [9], null), new RebuildRetry(1, 0, []));

        // Act
        rebuild.Finish("trace", At);

        // Assert
        rebuild.Status.Should().Be(ReportingRebuildStatus.Completed);
        rebuild.FailureReason.Should().BeNull();
        rebuild.TraceId.Should().BeNull();
        rebuild.FinishedAt.Should().Be(At);
        rebuild.Processed.Should().Be(5);
    }

    [Fact]
    public void Finish_Fails_WhenFailuresPastTheListStillCount()
    {
        // Arrange: more failures than the list holds, and the listed ones all repaired.
        var failed = Enumerable.Range(1, ReportingRebuild.ListedFailedIds + 10).Select(id => (long)id).ToList();
        var rebuild = Running(ReportingRebuildScopes.Completed);
        rebuild.RecordPage(new RebuildPage(0, 0, failed, null), At);
        rebuild.EndScope(new RebuildRetry(Repaired: ReportingRebuild.ListedFailedIds, Gone: 0, StillFailed: [.. failed.Skip(50)]), At);

        // Act
        rebuild.Finish("trace-1", At);

        // Assert
        rebuild.Status.Should().Be(ReportingRebuildStatus.Failed);
        rebuild.FailureReason.Should().Be(ReportingRebuildFailure.SubmissionsFailed);
        rebuild.FailedCount.Should().Be(10);
        rebuild.TraceId.Should().Be("trace-1");
        rebuild.Resumable.Should().BeFalse();
    }

    [Fact]
    public void FailedSubmissionIds_ListsAtMostFifty()
    {
        // Arrange
        var failed = Enumerable.Range(1, 80).Select(id => (long)id).ToList();
        var rebuild = Running(ReportingRebuildScopes.Completed);
        rebuild.RecordPage(new RebuildPage(0, 0, failed, null), At);

        // Act
        rebuild.EndScope(new RebuildRetry(0, 0, failed), At);

        // Assert
        rebuild.FailedSubmissionIds.Should().HaveCount(ReportingRebuild.ListedFailedIds);
        rebuild.FailedCount.Should().Be(80);
    }

    [Fact]
    public void Finish_BeforeTheLastScope_Throws()
    {
        // Arrange
        var rebuild = Running();

        // Act
        var finish = () => rebuild.Finish(null, At);

        // Assert
        finish.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Resume_StartsTheNextRunFromTheCursor()
    {
        // Arrange
        var rebuild = Running();
        rebuild.RecordJob(42);
        rebuild.RecordPage(new RebuildPage(100, 0, [], NextCursor: 300), At);
        rebuild.Stop(At);

        // Act
        rebuild.Resume(At.AddHours(1));

        // Assert
        rebuild.Status.Should().Be(ReportingRebuildStatus.Queued);
        rebuild.Run.Should().Be(2);
        rebuild.JobId.Should().BeNull();
        rebuild.Cursor.Should().Be(300);
        rebuild.Processed.Should().Be(100);
        rebuild.FailureReason.Should().BeNull();
        rebuild.FinishedAt.Should().BeNull();
        rebuild.ProgressAt.Should().Be(At.AddHours(1), "the sweep gives a resumed run its full stall limit");
    }

    [Fact]
    public void Resume_RefusesARebuildWhoseSubmissionsFailed()
    {
        // Arrange
        var rebuild = Done(new RebuildPage(0, 0, [1], null), new RebuildRetry(0, 0, [1]));
        rebuild.Finish(null, At);

        // Act
        var resume = () => rebuild.Resume(At);

        // Assert
        resume.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void AFinishedRebuild_TakesNoMorePages()
    {
        // Arrange
        var rebuild = Running();
        rebuild.Stop(At);

        // Act
        var record = () => rebuild.RecordPage(new RebuildPage(1, 0, [], null), At);

        // Assert
        record.Should().Throw<InvalidOperationException>();
    }

    private static ReportingRebuild Start(bool replace, bool force, params string[] scopes) =>
        ReportingRebuild.Start(new RebuildStart(1, 2, replace, force, scopes, StartedById: 3));

    // A replace over both scopes, or a forced rebuild of the scopes named: a replace must walk every scope.
    private static ReportingRebuild Running(params string[] scopes)
    {
        var rebuild = scopes.Length == 0
            ? Start(replace: true, force: true, [.. ReportingRebuildScopes.All])
            : Start(replace: false, force: true, scopes);
        rebuild.BeginRunning(At);
        return rebuild;
    }

    // A one-scope rebuild whose scope has ended, so it is ready to finish.
    private static ReportingRebuild Done(RebuildPage page, RebuildRetry retry)
    {
        var rebuild = Running(ReportingRebuildScopes.Completed);
        rebuild.RecordPage(page, At);
        rebuild.EndScope(retry, At);
        return rebuild;
    }
}
