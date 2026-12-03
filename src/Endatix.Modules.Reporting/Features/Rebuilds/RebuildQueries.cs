using System.Globalization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Reporting.Features.Rebuilds;

/// <summary>Reads a form's rebuilds, and starts again a run whose job was never enqueued.</summary>
internal static class RebuildQueries
{
    internal const string InProgressCode = "rebuild_in_progress";
    private const string InProgress = "This form already has a reporting rebuild in progress.";

    /// <summary>The form's latest rebuild, the one its readiness reports; null when it was never rebuilt.</summary>
    public static Task<ReportingRebuild?> LatestAsync(
        IReportingDbContext db,
        long tenantId,
        long formId,
        CancellationToken cancellationToken) =>
        db.ReportingRebuilds
            .Where(rebuild => rebuild.TenantId == tenantId && rebuild.FormId == formId)
            .OrderByDescending(rebuild => rebuild.Id)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>The form's unfinished rebuild, if any.</summary>
    public static Task<ReportingRebuild?> UnfinishedAsync(
        IReportingDbContext db,
        long tenantId,
        long formId,
        CancellationToken cancellationToken) =>
        db.ReportingRebuilds.FirstOrDefaultAsync(
            rebuild => rebuild.TenantId == tenantId
                && rebuild.FormId == formId
                && ReportingRebuildStatus.Unfinished.Contains(rebuild.Status),
            cancellationToken);

    /// <summary>
    /// A rebuild commits before its job is enqueued, so a crash between the two leaves it unfinished with no job.
    /// Enqueues it again, which the job's dedup key makes harmless, and reads it back.
    /// </summary>
    public static async Task HealAsync(
        IReportingDbContext db,
        IRebuildRunner runner,
        ReportingRebuild rebuild,
        CancellationToken cancellationToken)
    {
        if (rebuild is { IsUnfinished: true, JobId: null } && runner.RunsInBackground)
        {
            await runner.StartAsync(RefOf(rebuild), cancellationToken);
            await ((DbContext)db).Entry(rebuild).ReloadAsync(cancellationToken);
        }
    }

    public static RebuildRef RefOf(ReportingRebuild rebuild) =>
        new(rebuild.TenantId, rebuild.FormId, rebuild.Id, rebuild.Run);

    /// <summary>The 409 naming the form's unfinished rebuild, so the caller can poll it.</summary>
    public static Result<T> InProgressConflict<T>(long rebuildId) =>
        Result<T>.Conflict(
            new ExistingResource(InProgressCode, "rebuildId", rebuildId.ToString(CultureInfo.InvariantCulture)),
            InProgress);
}
