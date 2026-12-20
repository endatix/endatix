using System.Globalization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Modules.Reporting.Features.Rebuilds;

/// <summary>A form, addressed in its tenant.</summary>
internal sealed record RebuildForm(long TenantId, long FormId);

/// <summary>Reads a form's rebuilds.</summary>
internal static class RebuildQueries
{
    internal const string InProgressCode = "rebuild_in_progress";
    private const string InProgress = "This form already has a reporting rebuild in progress.";

    /// <summary>The form's latest rebuild, the one its readiness reports; null when it was never rebuilt.</summary>
    public static Task<ReportingRebuild?> LatestAsync(
        this IReportingDbContext db,
        RebuildForm form,
        CancellationToken cancellationToken) =>
        db.ReportingRebuilds
            .Where(rebuild => rebuild.TenantId == form.TenantId && rebuild.FormId == form.FormId)
            .OrderByDescending(rebuild => rebuild.Id)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>
    /// The rebuilds readiness reads: the form's latest, and the latest that walked each scope, each listed once. The
    /// latest walked at least one scope, so it is among them; none when the form was never rebuilt.
    /// </summary>
    public static async Task<IReadOnlyList<ReportingRebuild>> LatestPerScopeAsync(
        this IReportingDbContext db,
        RebuildForm form,
        CancellationToken cancellationToken)
    {
        List<ReportingRebuild> latest = [];
        foreach (var scope in ReportingRebuildScopes.All)
        {
            if (await db.LatestCoveringAsync(form, scope, cancellationToken) is { } rebuild
                && latest.TrueForAll(item => item.Id != rebuild.Id))
            {
                latest.Add(rebuild);
            }
        }

        return latest;
    }

    // A substring match on the comma-separated codes is exact: neither scope code contains the other.
    private static Task<ReportingRebuild?> LatestCoveringAsync(
        this IReportingDbContext db,
        RebuildForm form,
        string scope,
        CancellationToken cancellationToken) =>
        db.ReportingRebuilds
            .Where(rebuild => rebuild.TenantId == form.TenantId
                && rebuild.FormId == form.FormId
                && rebuild.Scopes.Contains(scope))
            .OrderByDescending(rebuild => rebuild.Id)
            .FirstOrDefaultAsync(cancellationToken);

    /// <summary>The form's unfinished rebuild, if any.</summary>
    public static Task<ReportingRebuild?> UnfinishedAsync(
        this IReportingDbContext db,
        RebuildForm form,
        CancellationToken cancellationToken) =>
        db.ReportingRebuilds.FirstOrDefaultAsync(
            rebuild => rebuild.TenantId == form.TenantId
                && rebuild.FormId == form.FormId
                && ReportingRebuildStatus.Unfinished.Contains(rebuild.Status),
            cancellationToken);

    public static RebuildRef RefOf(ReportingRebuild rebuild) =>
        new(rebuild.TenantId, rebuild.FormId, rebuild.Id, rebuild.Run);

    public static RebuildForm FormOf(ReportingRebuild rebuild) => new(rebuild.TenantId, rebuild.FormId);

    /// <summary>
    /// The 409 naming the form's unfinished rebuild, so the caller can poll it. A rebuild that finished by the time it
    /// was read leaves no id to name.
    /// </summary>
    public static Result<T> InProgressConflict<T>(ReportingRebuild? current) =>
        current is null
            ? Result<T>.Conflict(new ExistingResource(InProgressCode, "rebuildId", string.Empty), InProgress)
            : Result<T>.Conflict(
                new ExistingResource(InProgressCode, "rebuildId", current.Id.ToString(CultureInfo.InvariantCulture)),
                InProgress);
}
