using Endatix.Core.Abstractions;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Reporting.Features.Rebuilds;

/// <summary>
/// Stops rebuilds nobody is moving and deletes old ones. An unfinished rebuild with no saved page for
/// <see cref="StallLimit"/> stops, resumable: the state a dead-lettered or hung job, or a job never enqueued, leaves.
/// A finished rebuild is deleted <see cref="Kept"/> after it finished, unless it is the latest of one of its scopes,
/// which readiness reads (the form's latest always is).
/// </summary>
/// <remarks>
/// Each stop is the aggregate's own, saved against the status and run it was read with, so sweeps on several nodes,
/// and a run saving a page meanwhile, settle as compare-and-set. It runs without a request, where the ambient tenant
/// filter lets every tenant's rows through.
/// </remarks>
internal sealed class RebuildSweep(IReportingDbContext db, IDateTimeProvider clock, IRebuildRunner runner) : IPeriodicSweep
{
    public static readonly TimeSpan StallLimit = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long a rebuild may wait queued before it stops: its job may wait behind others (two run at once, an hour
    /// each at most), so only a job that was lost or dead-lettered before its first page waits this long.
    /// </summary>
    public static readonly TimeSpan QueuedLimit = TimeSpan.FromHours(6);
    public static readonly TimeSpan Kept = TimeSpan.FromDays(7);

    private const int Batch = 100;

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        await StopStalledAsync(cancellationToken);
        await DeleteOldAsync(cancellationToken);
    }

    /// <summary>Stops, in batches, every unfinished rebuild with no progress since the cutoff; returns how many.</summary>
    public async Task<int> StopStalledAsync(CancellationToken cancellationToken)
    {
        var now = clock.Now.UtcDateTime;
        var stopped = 0;
        List<ReportingRebuild> stalled;
        do
        {
            stalled = await Stalled(now).Take(Batch).ToListAsync(cancellationToken);
            stopped += await StopAsync(stalled, now, cancellationToken);
            db.ChangeTracker.Clear();
        }
        while (stalled.Count == Batch);

        return stopped;
    }

    private IQueryable<ReportingRebuild> Stalled(DateTime now)
    {
        var running = now - StallLimit;
        // Without a job queue nothing waits: a queued rebuild is one a request left, so it gets the stall limit.
        var queued = now - (runner.Queues ? QueuedLimit : StallLimit);
        return db.ReportingRebuilds
            .Where(rebuild => (rebuild.Status == ReportingRebuildStatus.Running && (rebuild.ProgressAt ?? rebuild.CreatedAt) < running)
                || (rebuild.Status == ReportingRebuildStatus.Queued && (rebuild.ProgressAt ?? rebuild.CreatedAt) < queued))
            .OrderBy(rebuild => rebuild.Id);
    }

    // A run that saved a page first keeps going; the next sweep looks again.
    private async Task<int> StopAsync(List<ReportingRebuild> stalled, DateTime now, CancellationToken cancellationToken)
    {
        var stopped = 0;
        foreach (var rebuild in stalled)
        {
            rebuild.Stop(now);
            stopped += await ((DbContext)db).SaveUnlessMovedAsync(cancellationToken) ? 1 : 0;
        }

        return stopped;
    }

    /// <summary>Deletes the finished rebuilds past <see cref="Kept"/> that readiness no longer reads; returns how many.</summary>
    public Task<int> DeleteOldAsync(CancellationToken cancellationToken)
    {
        var cutoff = clock.Now.UtcDateTime - Kept;
        const string completed = ReportingRebuildScopes.Completed;
        const string incomplete = ReportingRebuildScopes.Incomplete;

        // Each scope the rebuild walked has a newer rebuild of the form that walked it too. A substring match on the
        // comma-separated codes is exact: neither scope code contains the other.
        return db.ReportingRebuilds
            .Where(rebuild => !ReportingRebuildStatus.Unfinished.Contains(rebuild.Status)
                && rebuild.FinishedAt < cutoff
                && (!rebuild.Scopes.Contains(completed) || db.ReportingRebuilds.Any(newer => newer.TenantId == rebuild.TenantId
                    && newer.FormId == rebuild.FormId
                    && newer.Id > rebuild.Id
                    && newer.Scopes.Contains(completed)))
                && (!rebuild.Scopes.Contains(incomplete) || db.ReportingRebuilds.Any(newer => newer.TenantId == rebuild.TenantId
                    && newer.FormId == rebuild.FormId
                    && newer.Id > rebuild.Id
                    && newer.Scopes.Contains(incomplete))))
            .ExecuteDeleteAsync(cancellationToken);
    }
}

/// <summary>Runs the <see cref="RebuildSweep"/> shortly after start, then every few minutes, on every node.</summary>
internal sealed class RebuildSweepService(IServiceScopeFactory scopes, ILogger<RebuildSweepService> logger)
    : PeriodicSweepService<RebuildSweep>(scopes, logger, Schedule)
{
    // Well inside the stall limit, so a stalled rebuild frees its form soon after the limit passes.
    private static readonly PeriodicSweepSchedule Schedule =
        new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), "reporting rebuild sweep");
}
