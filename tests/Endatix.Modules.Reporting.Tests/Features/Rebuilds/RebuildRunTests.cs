using Ardalis.Specification;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.FlattenedSubmission;
using Endatix.Modules.Reporting.Features.Rebuilds;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Reporting.Tests.Features.Rebuilds;

public sealed class RebuildRunTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RebuildTestDb _store = new();
    private readonly ISubmissionBackfillProcessor _backfill = Substitute.For<ISubmissionBackfillProcessor>();
    private readonly ISubmissionFlatteningProcessor _flattening = Substitute.For<ISubmissionFlatteningProcessor>();
    private readonly IRepository<Submission> _submissions = Substitute.For<IRepository<Submission>>();
    private readonly ILogger<RebuildRun> _logger = Substitute.For<ILogger<RebuildRun>>();
    private readonly RebuildRun _run;

    public RebuildRunTests()
    {
        var clock = Substitute.For<IDateTimeProvider>();
        clock.Now.Returns(DateTimeOffset.UtcNow);
        _logger.IsEnabled(LogLevel.Information).Returns(true);
        _run = new RebuildRun(
            _store.Scopes(services => services
                .AddSingleton(_backfill)
                .AddSingleton(_flattening)
                .AddSingleton(_submissions)),
            clock,
            _logger);
    }

    [Fact]
    public async Task RunAsync_WalksEveryScopePageByPage_AndCompletes()
    {
        // Arrange
        var rebuild = await _store.AddAsync(RebuildTestDb.New(), Ct);
        _backfill.BackfillFormAsync(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID, Arg.Any<SubmissionBackfillOptions>(), Arg.Any<CancellationToken>())
            .Returns(Page(processed: 2, nextCursor: 10), Page(processed: 1), Page(processed: 4));

        // Act
        var result = await _run.RunAsync(RebuildQueries.RefOf(rebuild), "job 1 attempt 1", Ct);

        // Assert
        result.IsSuccess.Should().BeTrue();
        var finished = await _store.ReadAsync(rebuild.Id, Ct);
        finished.Status.Should().Be(ReportingRebuildStatus.Completed);
        finished.Processed.Should().Be(7);
        finished.Scope.Should().Be(ReportingRebuildScopes.Done);
        await _backfill.Received(1).BackfillFormAsync(
            RebuildTestDb.TENANT_ID,
            RebuildTestDb.FORM_ID,
            new SubmissionBackfillOptions(RebuildRun.PageSize, 10, false, SubmissionBackfillCompletion.Completed),
            Arg.Any<CancellationToken>());
        await _backfill.Received(1).BackfillFormAsync(
            RebuildTestDb.TENANT_ID,
            RebuildTestDb.FORM_ID,
            new SubmissionBackfillOptions(RebuildRun.PageSize, null, false, SubmissionBackfillCompletion.Incomplete),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_RetriesTheScopesFailedSubmissions_AndFailsWithThoseStillFailing()
    {
        // Arrange
        var rebuild = await _store.AddAsync(RebuildTestDb.New(scopes: [ReportingRebuildScopes.Incomplete]), Ct);
        _backfill.BackfillFormAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<SubmissionBackfillOptions>(), Arg.Any<CancellationToken>())
            .Returns(Page(processed: 1, failed: [5, 6, 7]));
        Retry(5).Returns(true);
        Retry(6).Returns(false);
        Retry(7).Returns<bool>(_ => throw new InvalidOperationException("flatten failed"));

        // Act
        await _run.RunAsync(RebuildQueries.RefOf(rebuild), "job 1 attempt 1", Ct);

        // Assert
        var finished = await _store.ReadAsync(rebuild.Id, Ct);
        finished.Status.Should().Be(ReportingRebuildStatus.Failed);
        finished.FailureReason.Should().Be(ReportingRebuildFailure.SubmissionsFailed);
        finished.TraceId.Should().Be("job 1 attempt 1");
        finished.Processed.Should().Be(2);
        finished.Skipped.Should().Be(1);
        finished.FailedSubmissionIds.Should().Equal(7);
        await _flattening.Received(1).TryBackfillAsync(Key(5), true, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, ReportingRebuildStatus.Completed)]
    [InlineData(false, ReportingRebuildStatus.Failed)]
    public async Task RunAsync_WhenAForcedRetryProducesNoRow_CountsItGoneOnlyWhenTheSubmissionWasDeleted(
        bool deleted,
        string status)
    {
        // Arrange
        var rebuild = await _store.AddAsync(RebuildTestDb.New(force: true, scopes: [ReportingRebuildScopes.Completed]), Ct);
        _backfill.BackfillFormAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<SubmissionBackfillOptions>(), Arg.Any<CancellationToken>())
            .Returns(Page(processed: 0, failed: [5]));
        Retry(5).Returns(false);
        _submissions.SingleOrDefaultAsync(
                Arg.Any<ISingleResultSpecification<Submission, SubmissionDeletionState>>(),
                Arg.Any<CancellationToken>())
            .Returns(new SubmissionDeletionState(RebuildTestDb.FORM_ID, deleted, false));

        // Act
        await _run.RunAsync(RebuildQueries.RefOf(rebuild), attempt: null, Ct);

        // Assert
        (await _store.ReadAsync(rebuild.Id, Ct)).Status.Should().Be(status);
    }

    [Fact]
    public async Task RunAsync_WhenTheRebuildIsGone_EndsWithSuccessAndWritesNothing()
    {
        // Act
        var result = await _run.RunAsync(new RebuildRef(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID, 99, 1), null, Ct);

        // Assert
        result.IsSuccess.Should().BeTrue();
        await _backfill.DidNotReceive().BackfillFormAsync(
            Arg.Any<long>(), Arg.Any<long>(), Arg.Any<SubmissionBackfillOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_WhenTheRequestIsCancelled_RunsNoFurtherPage()
    {
        // Arrange
        var rebuild = await _store.AddAsync(RebuildTestDb.New(), Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _backfill.BackfillFormAsync(Arg.Any<long>(), Arg.Any<long>(), Arg.Any<SubmissionBackfillOptions>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cancel.Cancel();
                return Page(processed: 1, nextCursor: 3);
            });

        // Act
        var run = () => _run.RunAsync(RebuildQueries.RefOf(rebuild), null, cancel.Token);

        // Assert
        await run.Should().ThrowAsync<OperationCanceledException>();
        await _backfill.Received(1).BackfillFormAsync(
            Arg.Any<long>(), Arg.Any<long>(), Arg.Any<SubmissionBackfillOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_WhenTheRefNamesAnotherTenant_RunsNothing()
    {
        // Arrange
        var rebuild = await _store.AddAsync(RebuildTestDb.New(), Ct);
        var otherTenant = RebuildQueries.RefOf(rebuild) with { TenantId = RebuildTestDb.OTHER_TENANT_ID };

        // Act
        await _run.RunAsync(otherTenant, attempt: null, Ct);

        // Assert
        (await _store.ReadAsync(rebuild.Id, Ct)).Status.Should().Be(ReportingRebuildStatus.Queued);
        await _backfill.DidNotReceive().BackfillFormAsync(
            Arg.Any<long>(), Arg.Any<long>(), Arg.Any<SubmissionBackfillOptions>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StopIfRunningAsync_StopsAnUnfinishedRebuildSoItResumes()
    {
        // Arrange
        var rebuild = await _store.AddAsync(RebuildTestDb.New(), Ct);

        // Act
        await _run.StopIfRunningAsync(RebuildQueries.RefOf(rebuild), Ct);

        // Assert
        (await _store.ReadAsync(rebuild.Id, Ct)).Resumable.Should().BeTrue();
    }

    [Fact]
    public async Task StopIfRunningAsync_LeavesAFinishedRebuildAsItIs()
    {
        // Arrange
        var rebuild = await _store.AddAsync(RebuildTestDb.Completed(), Ct);

        // Act
        await _run.StopIfRunningAsync(RebuildQueries.RefOf(rebuild), Ct);

        // Assert
        (await _store.ReadAsync(rebuild.Id, Ct)).Status.Should().Be(ReportingRebuildStatus.Completed);
    }

    private Task<bool> Retry(long submissionId) =>
        _flattening.TryBackfillAsync(Key(submissionId), Arg.Any<bool>(), Arg.Any<CancellationToken>());

    private static FlattenedSubmissionKey Key(long submissionId) =>
        new(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID, submissionId);

    private static SubmissionBackfillResult Page(int processed, long? nextCursor = null, IReadOnlyList<long>? failed = null) =>
        new(RebuildTestDb.FORM_ID, processed, processed, 0, failed?.Count ?? 0, nextCursor is not null, nextCursor, failed ?? []);
}
