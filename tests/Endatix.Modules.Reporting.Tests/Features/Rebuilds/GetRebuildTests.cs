using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.Rebuilds;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using FlattenedSubmissionEntity = Endatix.Modules.Reporting.Domain.FlattenedSubmission;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Tests.Features.Rebuilds;

public sealed class GetRebuildTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RebuildTestDb _store = new();
    private readonly IRebuildRunner _runner = Substitute.For<IRebuildRunner>();
    private readonly IUniqueConstraintViolationChecker _violations = Substitute.For<IUniqueConstraintViolationChecker>();
    private readonly IDateTimeProvider _clock = Substitute.For<IDateTimeProvider>();

    public GetRebuildTests()
    {
        _clock.Now.Returns(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task GetCurrent_WhenTheFormWasNeverRebuilt_ReturnsNotFound()
    {
        // Arrange
        await using var db = _store.Open();
        GetCurrentRebuildHandler handler = new(db, _runner);

        // Act
        var result = await handler.Handle(new GetCurrentRebuildQuery(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID), Ct);

        // Assert
        result.Status.Should().Be(ResultStatus.NotFound);
        await _runner.DidNotReceive().HealAsync(Arg.Any<ReportingRebuild>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetCurrent_ReturnsTheLatestRebuildAndHealsIt()
    {
        // Arrange
        await _store.AddAsync(RebuildTestDb.Completed(), Ct);
        var latest = await _store.AddAsync(RebuildTestDb.New(), Ct);
        await _store.AddAsync(RebuildTestDb.New(formId: RebuildTestDb.FORM_ID + 1), Ct);
        await using var db = _store.Open();
        GetCurrentRebuildHandler handler = new(db, _runner);

        // Act
        var result = await handler.Handle(new GetCurrentRebuildQuery(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID), Ct);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.RebuildId.Should().Be(latest.Id);
        result.Value.Status.Should().Be(ReportingRebuildStatus.Queued);
        await _runner.Received(1).HealAsync(Arg.Is<ReportingRebuild>(rebuild => rebuild.Id == latest.Id), Ct);
    }

    [Fact]
    public async Task Resume_WhenTheRebuildIsMissing_ReturnsNotFound()
    {
        // Arrange
        await using var db = _store.Open();

        // Act
        var result = await Resume(db).Handle(Command(rebuildId: 42), Ct);

        // Assert
        result.Status.Should().Be(ResultStatus.NotFound);
    }

    [Fact]
    public async Task Resume_WhenForcedAndTheCallerMayNotForce_ReturnsForbidden()
    {
        // Arrange
        var stopped = await _store.AddAsync(RebuildTestDb.Stopped(force: true), Ct);
        await using var db = _store.Open();

        // Act
        var result = await Resume(db).Handle(Command(stopped.Id, mayForce: false), Ct);

        // Assert
        result.Status.Should().Be(ResultStatus.Forbidden);
        await _runner.DidNotReceive().StartAsync(Arg.Any<RebuildRef>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Resume_WhenTheRebuildIsNotStopped_ReturnsConflict()
    {
        // Arrange
        var running = await _store.AddAsync(RebuildTestDb.New(), Ct);
        await using var db = _store.Open();

        // Act
        var result = await Resume(db).Handle(Command(running.Id), Ct);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Existing.Should().BeNull();
    }

    [Fact]
    public async Task Resume_WhenANewerRebuildFollowedIt_ReturnsConflict()
    {
        // Arrange
        var stopped = await _store.AddAsync(RebuildTestDb.Stopped(), Ct);
        await _store.AddAsync(RebuildTestDb.Completed(), Ct);
        await using var db = _store.Open();

        // Act
        var result = await Resume(db).Handle(Command(stopped.Id), Ct);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        (await _store.ReadAsync(stopped.Id, Ct)).Status.Should().Be(ReportingRebuildStatus.Failed);
    }

    [Fact]
    public async Task Resume_WhenStoppedAndLatest_StartsANewRunAndReturnsIt()
    {
        // Arrange
        var stopped = await _store.AddAsync(RebuildTestDb.Stopped(force: true), Ct);
        await using var db = _store.Open();

        // Act
        var result = await Resume(db).Handle(Command(stopped.Id, mayForce: true), Ct);

        // Assert
        result.IsSuccess.Should().BeTrue();
        result.Value.Status.Should().Be(ReportingRebuildStatus.Queued);
        await _runner.Received(1).StartAsync(
            new RebuildRef(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID, stopped.Id, 2), Ct);
    }

    [Fact]
    public async Task Resume_WhenAnotherResumeMovedItFirst_ReturnsConflict()
    {
        // Arrange
        var stopped = await _store.AddAsync(RebuildTestDb.Stopped(), Ct);
        await using var db = new FailingSaveDb(_store.Open(), new DbUpdateConcurrencyException("moved"));

        // Act
        var result = await Resume(db).Handle(Command(stopped.Id), Ct);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Existing.Should().BeNull();
        await _runner.DidNotReceive().StartAsync(Arg.Any<RebuildRef>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Resume_WhenAnotherRebuildHoldsTheForm_ReturnsConflictNamingIt()
    {
        // Arrange
        var stopped = await _store.AddAsync(RebuildTestDb.Stopped(), Ct);
        DbUpdateException race = new("unique");
        _violations.AnalyzeUniqueConstraint(race)
            .Returns(new UniqueConstraintViolationResult(true, ReportingRebuild.OneUnfinishedPerForm, null));
        await using var db = new FailingSaveDb(_store.Open(), race);

        // Act
        var result = await Resume(db).Handle(Command(stopped.Id), Ct);

        // Assert
        result.Status.Should().Be(ResultStatus.Conflict);
        result.Existing.Should().NotBeNull();
        result.Existing!.ErrorCode.Should().Be(RebuildQueries.InProgressCode);
    }

    private ResumeRebuildHandler Resume(IReportingDbContext db) => new(db, _violations, _runner, _clock);

    private static ResumeRebuildCommand Command(long rebuildId, bool mayForce = true) =>
        new(RebuildTestDb.TENANT_ID, RebuildTestDb.FORM_ID, rebuildId, mayForce);
}

/// <summary>A context whose save fails with the given exception, for the races in-memory cannot raise.</summary>
internal sealed class FailingSaveDb(ReportingDbContextBase inner, Exception failure) : IReportingDbContext, IAsyncDisposable
{
    public DbSet<FormSchemaEntity> FormSchemas => inner.FormSchemas;

    public DbSet<FlattenedSubmissionEntity> FlattenedSubmissions => inner.FlattenedSubmissions;

    public DbSet<ExportFormat> ExportFormats => inner.ExportFormats;

    public DbSet<SurveyTypeExportMapping> SurveyTypeExportMappings => inner.SurveyTypeExportMappings;

    public DbSet<CoreSubmissionRow> CoreSubmissionRows => inner.CoreSubmissionRows;

    public DbSet<SubmissionView> SubmissionViews => inner.SubmissionViews;

    public DbSet<ReportingRebuild> ReportingRebuilds => inner.ReportingRebuilds;

    public ChangeTracker ChangeTracker => inner.ChangeTracker;

    public DatabaseFacade Database => inner.Database;

    public int Saves { get; private set; }

    public long GetTenantId() => inner.GetTenantId();

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        Saves++;
        return Task.FromException<int>(failure);
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
