using System.Diagnostics.CodeAnalysis;
using Endatix.Modules.Reporting.Domain;

namespace Endatix.Modules.Reporting.Features.Rebuilds;

/// <summary>One reporting rebuild as the Hub polls it.</summary>
[Experimental("ENDATIX0007")]
public sealed record RebuildView(
    long RebuildId,
    long FormId,
    RebuildModeView Mode,
    string Status,
    string? FailureReason,
    RebuildProgressView Progress,
    IReadOnlyList<long> FailedSubmissionIds,
    string? TraceId,
    bool Resumable,
    DateTime StartedAt,
    DateTime? ProgressAt,
    DateTime? FinishedAt)
{
    internal static RebuildView Of(ReportingRebuild rebuild) => new(
        rebuild.Id,
        rebuild.FormId,
        new RebuildModeView(rebuild.Replace, rebuild.Force, rebuild.ScopeList),
        rebuild.Status,
        rebuild.FailureReason,
        new RebuildProgressView(rebuild.Scope, rebuild.Processed, rebuild.Skipped, rebuild.FailedCount),
        rebuild.FailedSubmissionIds,
        rebuild.TraceId,
        rebuild.Resumable,
        rebuild.CreatedAt,
        rebuild.ProgressAt,
        rebuild.FinishedAt);
}

/// <summary>What a rebuild does: replace the schema and rows, flatten every submission again, and which scopes.</summary>
[Experimental("ENDATIX0007")]
public sealed record RebuildModeView(bool Replace, bool Force, IReadOnlyList<string> Scopes);

/// <summary>Where a rebuild is: its scope (or <c>done</c>) and its counts so far.</summary>
[Experimental("ENDATIX0007")]
public sealed record RebuildProgressView(string Scope, int Processed, int Skipped, int Failed);

/// <summary>
/// Whether a form's reporting rows are whole, scope by scope: <c>complete</c> (every scope's latest rebuild completed,
/// or none walked it), <c>running</c> (a rebuild is queued or running), or <c>incomplete</c> (the latest rebuild of a
/// scope failed; the newest such rebuild is named). Only <c>complete</c> exports.
/// </summary>
[Experimental("ENDATIX0007")]
public sealed record RebuildReadiness(
    string State,
    long? RebuildId = null,
    int? Processed = null,
    string? FailureReason = null,
    int? Failed = null,
    string? TraceId = null,
    bool? Resumable = null)
{
    /// <summary>Every scope's latest rebuild completed, or none walked it: export.</summary>
    public const string Complete = "complete";
    /// <summary>A rebuild is queued or running: wait.</summary>
    public const string Running = "running";
    /// <summary>A scope's latest rebuild failed: resume it or start another before an export.</summary>
    public const string Incomplete = "incomplete";

    /// <summary>
    /// Readiness from <paramref name="latestPerScope"/>, the latest rebuild of each scope. An unfinished rebuild is
    /// always the form's latest. A failed rebuild a newer one followed reports not resumable: only the latest resumes.
    /// </summary>
    internal static RebuildReadiness Of(IReadOnlyList<ReportingRebuild> latestPerScope)
    {
        if (latestPerScope.FirstOrDefault(rebuild => rebuild.IsUnfinished) is { } unfinished)
        {
            return new(Running, unfinished.Id, unfinished.Processed);
        }

        var failed = latestPerScope
            .Where(rebuild => rebuild.Status != ReportingRebuildStatus.Completed)
            .MaxBy(rebuild => rebuild.Id);
        if (failed is null)
        {
            return new(Complete);
        }

        var latestId = latestPerScope.Max(rebuild => rebuild.Id);
        return new(Incomplete, failed.Id,
            FailureReason: failed.FailureReason,
            Failed: failed.FailedCount,
            TraceId: failed.TraceId,
            Resumable: failed.Resumable && failed.Id == latestId);
    }
}
