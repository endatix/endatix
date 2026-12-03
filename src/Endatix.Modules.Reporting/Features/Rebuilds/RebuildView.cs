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
/// Whether a form's reporting rows are whole, from its latest rebuild: <c>complete</c> (no rebuild, or the latest
/// completed), <c>running</c> (queued or running), or <c>incomplete</c> (the latest failed). Only <c>complete</c> exports.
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
    /// <summary>No rebuild, or the latest completed: export.</summary>
    public const string Complete = "complete";
    /// <summary>A rebuild is queued or running: wait.</summary>
    public const string Running = "running";
    /// <summary>The latest rebuild failed: resume it or start another before an export.</summary>
    public const string Incomplete = "incomplete";

    internal static RebuildReadiness Of(ReportingRebuild? latest) =>
        latest switch
        {
            null or { Status: ReportingRebuildStatus.Completed } => new(Complete),
            { IsUnfinished: true } => new(Running, latest.Id, latest.Processed),
            _ => new(Incomplete, latest.Id,
                FailureReason: latest.FailureReason,
                Failed: latest.FailedCount,
                TraceId: latest.TraceId,
                Resumable: latest.Resumable),
        };
}
