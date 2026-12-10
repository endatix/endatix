using Endatix.Core.Abstractions;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.Rebuilds;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Endatix.IntegrationTests;

/// <summary>The rebuild sweep: the queued stop and the retention delete, with the sweep's clock injected.</summary>
public sealed partial class ReportingRebuildFlowTests
{
    private const long SweepTenantId = 1;

    [Fact]
    public async Task A_queued_rebuild_stops_after_the_queued_limit_and_not_the_stall_limit()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, ct);
        var queued = (await AddRebuildsAsync(host, ct, Rebuild(formId: 7_001)))[0];

        // Act
        var stoppedAtStallLimit = await StopStalledAtAsync(host, queued.CreatedAt + RebuildSweep.StallLimit + TimeSpan.FromMinutes(1), ct);
        var afterStallLimit = await RebuildByIdAsync(host, queued.Id, ct);
        var stoppedAtQueuedLimit = await StopStalledAtAsync(host, queued.CreatedAt + RebuildSweep.QueuedLimit + TimeSpan.FromMinutes(1), ct);
        var afterQueuedLimit = await RebuildByIdAsync(host, queued.Id, ct);

        // Assert
        stoppedAtStallLimit.Should().Be(0);
        afterStallLimit!.Status.Should().Be(ReportingRebuildStatus.Queued);
        stoppedAtQueuedLimit.Should().Be(1);
        afterQueuedLimit!.Status.Should().Be(ReportingRebuildStatus.Failed);
        afterQueuedLimit.FailureReason.Should().Be(ReportingRebuildFailure.Stopped);
        afterQueuedLimit.Resumable.Should().BeTrue();
    }

    [Fact]
    public async Task Without_a_job_queue_a_queued_rebuild_stops_after_the_stall_limit()
    {
        // Arrange: on a host that runs rebuilds in the request, a queued rebuild is one a request left behind.
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture, inlineRebuilds: true);
        await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, ct);
        var queued = (await AddRebuildsAsync(host, ct, Rebuild(formId: 7_002)))[0];

        // Act
        var stoppedBeforeStallLimit = await StopStalledAtAsync(host, queued.CreatedAt + RebuildSweep.StallLimit - TimeSpan.FromMinutes(1), ct);
        var stoppedAfterStallLimit = await StopStalledAtAsync(host, queued.CreatedAt + RebuildSweep.StallLimit + TimeSpan.FromMinutes(1), ct);
        var afterStallLimit = await RebuildByIdAsync(host, queued.Id, ct);

        // Assert
        stoppedBeforeStallLimit.Should().Be(0);
        stoppedAfterStallLimit.Should().Be(1);
        afterStallLimit!.Status.Should().Be(ReportingRebuildStatus.Failed);
        afterStallLimit.FailureReason.Should().Be(ReportingRebuildFailure.Stopped);
        afterStallLimit.Resumable.Should().BeTrue();
    }

    [Fact]
    public async Task Retention_deletes_old_finished_rebuilds_and_keeps_each_scopes_latest_and_unfinished_ones()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, ct);
        var now = DateTime.UtcNow;
        var old = now - RebuildSweep.Kept - TimeSpan.FromDays(1);
        var recent = now - TimeSpan.FromDays(1);
        var rows = await AddRebuildsAsync(
            host,
            ct,
            // Form A: a failed Full recompile, then a completed-only Prepare; the Full is still the incomplete scope's latest.
            Rebuild(formId: 7_101, finishedAt: old),
            Rebuild(formId: 7_101, finishedAt: old, failed: true),
            Rebuild(formId: 7_101, finishedAt: old, scopes: [ReportingRebuildScopes.Completed]),
            // Form B: an unfinished rebuild older than finished ones.
            Rebuild(formId: 7_102),
            Rebuild(formId: 7_102, finishedAt: old),
            Rebuild(formId: 7_102, finishedAt: old),
            // Form C: an old lone rebuild, and on form D one finished too recently to delete.
            Rebuild(formId: 7_103, finishedAt: old),
            Rebuild(formId: 7_104, finishedAt: recent),
            Rebuild(formId: 7_104, finishedAt: recent));

        // Act
        var deleted = await DeleteOldAtAsync(host, now, ct);
        var kept = await RebuildIdsAsync(host, ct);

        // Assert
        var expectedKept = new[] { rows[1], rows[2], rows[3], rows[5], rows[6], rows[7], rows[8] }.Select(row => row.Id);
        kept.Should().BeEquivalentTo(expectedKept);
        deleted.Should().Be(2, "form A's first rebuild and form B's older finished one");
    }

    private sealed record RebuildRow(long FormId, IReadOnlyList<string>? Scopes, DateTime? FinishedAt, bool Failed);

    private static RebuildRow Rebuild(long formId, DateTime? finishedAt = null, bool failed = false, IReadOnlyList<string>? scopes = null) =>
        new(formId, scopes, finishedAt, failed);

    // Each row through the aggregate, in order, so ids rise as listed. A row with no finish time stays queued.
    private static async Task<List<ReportingRebuild>> AddRebuildsAsync(
        ReportingWebHost host,
        CancellationToken ct,
        params RebuildRow[] rows)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReportingDbContextBase>();
        List<ReportingRebuild> added = [];
        foreach (var row in rows)
        {
            var rebuild = ReportingRebuild.Start(new RebuildStart(
                SweepTenantId, row.FormId, Replace: false, Force: false, row.Scopes ?? ReportingRebuildScopes.All, StartedById: null));
            if (row.FinishedAt is { } at)
            {
                Finish(rebuild, at, row.Failed);
            }

            db.ReportingRebuilds.Add(rebuild);
            await db.SaveChangesAsync(ct);
            added.Add(rebuild);
        }

        return added;
    }

    private static void Finish(ReportingRebuild rebuild, DateTime at, bool failed)
    {
        rebuild.BeginRunning(at);
        foreach (var _ in rebuild.ScopeList)
        {
            rebuild.RecordPage(new RebuildPage(1, 0, failed ? [1] : [], NextCursor: null), at);
            rebuild.EndScope(new RebuildRetry(0, 0, failed ? [1] : []), at);
        }

        rebuild.Finish(traceId: null, at);
    }

    private static async Task<int> StopStalledAtAsync(ReportingWebHost host, DateTime now, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await SweepAt(scope, now).StopStalledAsync(ct);
    }

    private static async Task<int> DeleteOldAtAsync(ReportingWebHost host, DateTime now, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await SweepAt(scope, now).DeleteOldAsync(ct);
    }

    private static RebuildSweep SweepAt(AsyncServiceScope scope, DateTime now)
    {
        var clock = Substitute.For<IDateTimeProvider>();
        clock.Now.Returns(new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)));
        return new RebuildSweep(
            scope.ServiceProvider.GetRequiredService<IReportingDbContext>(),
            clock,
            scope.ServiceProvider.GetRequiredService<IRebuildRunner>());
    }

    private static async Task<ReportingRebuild?> RebuildByIdAsync(ReportingWebHost host, long id, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReportingDbContextBase>();
        return await db.ReportingRebuilds.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, ct);
    }

    private static async Task<List<long>> RebuildIdsAsync(ReportingWebHost host, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReportingDbContextBase>();
        return await db.ReportingRebuilds.IgnoreQueryFilters().Select(item => item.Id).ToListAsync(ct);
    }
}
