using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Ardalis.GuardClauses;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;

namespace Endatix.Modules.Reporting.Domain;

/// <summary>
/// One reporting rebuild of a form that a person started: a Full recompile (replace) or a Prepare. It walks each scope
/// of submissions in pages, saves its cursor after each page, retries the submissions that failed at the end of each
/// scope, and ends Completed, or Failed as stopped (resumable) or with submissions that still failed. A form has at
/// most one unfinished rebuild; the latest rebuild of each scope is the readiness the Hub reads before an export.
/// </summary>
/// <remarks><see cref="Status"/> and <see cref="Run"/> are concurrency tokens, so a run, the sweep and a resume that
/// race over one rebuild settle as compare-and-set.</remarks>
[Experimental("ENDATIX0007")]
public sealed class ReportingRebuild : BaseEntity, ITenantOwned, IAggregateRoot
{
    /// <summary>The unique filtered index that allows one unfinished rebuild per form.</summary>
    public const string OneUnfinishedPerForm = "IX_ReportingRebuilds_Unfinished";

    /// <summary>The most failed submission ids a rebuild lists.</summary>
    public const int ListedFailedIds = 50;

    /// <summary>The most failed ids a scope keeps for its end-of-scope retry; failures past it are not retried.</summary>
    public const int RetriedFailedIds = 1000;

    private ReportingRebuild()
    {
    }

    /// <summary>The tenant that owns the form.</summary>
    public long TenantId { get; private set; }

    /// <summary>The form whose reporting rows the rebuild prepares.</summary>
    public long FormId { get; private set; }

    /// <summary>Whether the rebuild replaced the schema and hard-deleted the form's rows when it started.</summary>
    public bool Replace { get; private set; }

    /// <summary>Whether every submission is flattened again, prepared or not.</summary>
    public bool Force { get; private set; }

    /// <summary>The scopes the rebuild walks, in order, as comma-separated <see cref="ReportingRebuildScopes"/> codes.</summary>
    public string Scopes { get; private set; } = string.Empty;

    /// <summary>A <see cref="ReportingRebuildStatus"/> code.</summary>
    public string Status { get; private set; } = ReportingRebuildStatus.Queued;

    /// <summary>Which run of the rebuild is current; a resume starts the next one, and a job pins the one it runs.</summary>
    public int Run { get; private set; } = 1;

    /// <summary>A <see cref="ReportingRebuildFailure"/> code once the rebuild failed.</summary>
    public string? FailureReason { get; private set; }

    /// <summary>The failing attempt's trace id, for support.</summary>
    public string? TraceId { get; private set; }

    /// <summary>The scope the run is in, or <see cref="ReportingRebuildScopes.Done"/> once every scope ended.</summary>
    public string Scope { get; private set; } = string.Empty;

    /// <summary>The last submission id of the scope's last saved page; null at the scope's start.</summary>
    public long? Cursor { get; private set; }

    /// <summary>Submissions flattened, repaired retries included.</summary>
    public int Processed { get; private set; }

    /// <summary>Submissions left as they were: already prepared, or deleted meanwhile.</summary>
    public int Skipped { get; private set; }

    /// <summary>How many submissions failed and were not repaired by a retry, listed or not.</summary>
    public int FailedCount { get; private set; }

    /// <summary>The scope's failed ids, waiting for its end-of-scope retry.</summary>
    public string PendingRetryIdsJson { get; private set; } = "[]";

    /// <summary>Failed ids that the retry did not repair, up to <see cref="ListedFailedIds"/>.</summary>
    public string FailedIdsJson { get; private set; } = "[]";

    /// <summary>The background job of the current run, when the host runs rebuilds as jobs.</summary>
    public long? JobId { get; private set; }

    /// <summary>The user who started the rebuild, when one did.</summary>
    public long? StartedById { get; private set; }

    /// <summary>When the run last saved a page; the sweep reads it to find a stalled rebuild.</summary>
    public DateTime? ProgressAt { get; private set; }

    /// <summary>When the rebuild completed or failed.</summary>
    public DateTime? FinishedAt { get; private set; }

    /// <summary>Whether the rebuild is queued or running, and so holds its form.</summary>
    public bool IsUnfinished => ReportingRebuildStatus.Unfinished.Contains(Status);

    /// <summary>A stopped rebuild resumes from its cursor; one whose submissions failed starts over.</summary>
    public bool Resumable => Status == ReportingRebuildStatus.Failed && FailureReason == ReportingRebuildFailure.Stopped;

    /// <summary>The scopes the rebuild walks, in order.</summary>
    public IReadOnlyList<string> ScopeList => Scopes.Split(',', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Submissions that still failed after their retry, up to <see cref="ListedFailedIds"/>.</summary>
    public IReadOnlyList<long> FailedSubmissionIds => Ids(FailedIdsJson);

    /// <summary>The current scope's failed submissions, waiting for its end-of-scope retry.</summary>
    public IReadOnlyList<long> PendingRetryIds => Ids(PendingRetryIdsJson);

    /// <summary>Starts a rebuild, queued at the first of its scopes. A replace always forces.</summary>
    public static ReportingRebuild Start(RebuildStart start)
    {
        Guard.Against.NegativeOrZero(start.TenantId);
        Guard.Against.NegativeOrZero(start.FormId);
        Guard.Against.NullOrEmpty(start.Scopes);
        Guard.Against.InvalidInput(start.Scopes, nameof(start.Scopes), ReportingRebuildScopes.AreValid, "Scopes must be completed or incomplete, once each.");
        Guard.Against.InvalidInput(start, nameof(start.Scopes), ReportingRebuildScopes.CoverTheRowsItDeletes, ReportingRebuildScopes.ReplaceNeedsEveryScope);
        return new ReportingRebuild
        {
            TenantId = start.TenantId,
            FormId = start.FormId,
            Replace = start.Replace,
            Force = start.Force || start.Replace,
            Scopes = string.Join(',', start.Scopes),
            Scope = start.Scopes[0],
            StartedById = start.StartedById,
        };
    }

    /// <summary>
    /// Records that the compile it started with cleared the form's flattened rows: a compile without replace replaces on
    /// its own on a form with no real submissions. The rebuild then is a replace, and walks every scope, so it never leaves
    /// rows deleted that readiness would report as complete.
    /// </summary>
    public void RecordRowsCleared()
    {
        if (Status != ReportingRebuildStatus.Queued || Cursor is not null || Processed + Skipped + FailedCount > 0)
        {
            throw new InvalidOperationException("Only a rebuild that has not started records the rows its compile cleared.");
        }

        // Not Force: the rows are gone, so every submission is flattened again anyway, and the starter, who may only
        // export, can still resume it.
        Replace = true;
        Scopes = string.Join(',', ReportingRebuildScopes.All);
        Scope = ReportingRebuildScopes.All[0];
    }

    /// <summary>Links the rebuild to the background job of its current run.</summary>
    public void RecordJob(long jobId) => JobId = jobId;

    /// <summary>Marks a queued rebuild running; a running one only records that its run is alive.</summary>
    public void BeginRunning(DateTime at)
    {
        EnsureUnfinished();
        Status = ReportingRebuildStatus.Running;
        ProgressAt = at;
    }

    /// <summary>
    /// Adds one page's counts. Returns true when the page was the scope's last: the scope then waits for
    /// <see cref="EndScope"/>, and the cursor stays where it was, so a crash before that redoes the last page.
    /// </summary>
    public bool RecordPage(RebuildPage page, DateTime at)
    {
        EnsureUnfinished();
        Processed += page.Processed;
        Skipped += page.Skipped;
        FailedCount += page.FailedSubmissionIds.Count;
        PendingRetryIdsJson = Json(PendingRetryIds.Concat(page.FailedSubmissionIds).Distinct().Take(RetriedFailedIds));
        ProgressAt = at;
        if (page.NextCursor is { } next)
        {
            Cursor = next;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Applies the end-of-scope retry and moves to the next scope. A repaired submission counts as processed, one deleted
    /// meanwhile as skipped; the rest stay failed and are listed up to <see cref="ListedFailedIds"/>.
    /// </summary>
    public void EndScope(RebuildRetry retry, DateTime at)
    {
        EnsureUnfinished();
        Processed += retry.Repaired;
        Skipped += retry.Gone;
        FailedCount -= retry.Repaired + retry.Gone;
        FailedIdsJson = Json(FailedSubmissionIds.Concat(retry.StillFailed).Distinct().Take(ListedFailedIds));
        PendingRetryIdsJson = "[]";
        Cursor = null;
        Scope = NextScope();
        ProgressAt = at;
    }

    /// <summary>Ends a rebuild whose scopes are all done: Completed, or Failed when submissions still failed.</summary>
    public void Finish(string? traceId, DateTime at)
    {
        EnsureUnfinished();
        if (Scope != ReportingRebuildScopes.Done)
        {
            throw new InvalidOperationException("A rebuild finishes only after its last scope.");
        }

        if (FailedCount == 0)
        {
            Status = ReportingRebuildStatus.Completed;
            FinishedAt = at;
            return;
        }

        Fail(ReportingRebuildFailure.SubmissionsFailed, traceId, at);
    }

    /// <summary>Ends a rebuild nothing will continue: a stalled run, or one its request left. It may resume.</summary>
    public void Stop(DateTime at, string? traceId = null)
    {
        EnsureUnfinished();
        Fail(ReportingRebuildFailure.Stopped, traceId, at);
    }

    /// <summary>
    /// Starts the next run of a stopped rebuild, which continues from the cursor and never replaces again. The resume
    /// counts as progress, so the sweep gives the new run its full stall limit.
    /// </summary>
    public void Resume(DateTime at)
    {
        if (!Resumable)
        {
            throw new InvalidOperationException("Only a stopped rebuild resumes.");
        }

        Status = ReportingRebuildStatus.Queued;
        FailureReason = null;
        TraceId = null;
        FinishedAt = null;
        JobId = null;
        ProgressAt = at;
        Run++;
    }

    private void Fail(string reason, string? traceId, DateTime at)
    {
        Status = ReportingRebuildStatus.Failed;
        FailureReason = reason;
        TraceId = traceId;
        FinishedAt = at;
    }

    private string NextScope()
    {
        var scopes = ScopeList.ToList();
        var index = scopes.IndexOf(Scope);
        return index >= 0 && index + 1 < scopes.Count ? scopes[index + 1] : ReportingRebuildScopes.Done;
    }

    private void EnsureUnfinished()
    {
        if (!IsUnfinished)
        {
            throw new InvalidOperationException($"The rebuild is {Status}.");
        }
    }

    private static List<long> Ids(string json) => JsonSerializer.Deserialize<List<long>>(json) ?? [];

    private static string Json(IEnumerable<long> ids) => JsonSerializer.Serialize(ids.ToList());
}

/// <summary>What a rebuild starts with.</summary>
[Experimental("ENDATIX0007")]
public sealed record RebuildStart(
    long TenantId,
    long FormId,
    bool Replace,
    bool Force,
    IReadOnlyList<string> Scopes,
    long? StartedById);

/// <summary>One saved page of a scope: its counts, its failed ids, and the cursor after it (null on the last page).</summary>
[Experimental("ENDATIX0007")]
public sealed record RebuildPage(int Processed, int Skipped, IReadOnlyList<long> FailedSubmissionIds, long? NextCursor);

/// <summary>What the end-of-scope retry did with the scope's failed ids.</summary>
[Experimental("ENDATIX0007")]
public sealed record RebuildRetry(int Repaired, int Gone, IReadOnlyList<long> StillFailed);

/// <summary>Rebuild status codes, as stored and on the wire.</summary>
[Experimental("ENDATIX0007")]
public static class ReportingRebuildStatus
{
    /// <summary>Recorded; its run has not saved a page yet.</summary>
    public const string Queued = "queued";
    /// <summary>Its run has saved at least one page.</summary>
    public const string Running = "running";
    /// <summary>Every submission was flattened.</summary>
    public const string Completed = "completed";
    /// <summary>Stopped, or some submissions still failed; see the failure reason.</summary>
    public const string Failed = "failed";

    /// <summary>The statuses the one-unfinished-per-form index covers.</summary>
    public static readonly IReadOnlyList<string> Unfinished = [Queued, Running];
}

/// <summary>Why a rebuild failed, as stored and on the wire.</summary>
[Experimental("ENDATIX0007")]
public static class ReportingRebuildFailure
{
    /// <summary>The run stopped before it finished; resume continues from the cursor.</summary>
    public const string Stopped = "stopped";

    /// <summary>Every scope ran, and some submissions still failed after their retry.</summary>
    public const string SubmissionsFailed = "submissionsFailed";
}

/// <summary>The scopes a rebuild walks, as stored and on the wire.</summary>
[Experimental("ENDATIX0007")]
public static class ReportingRebuildScopes
{
    /// <summary>Completed submissions.</summary>
    public const string Completed = "completed";
    /// <summary>Incomplete (partial) submissions.</summary>
    public const string Incomplete = "incomplete";
    /// <summary>Every scope ended; the rebuild finishes next.</summary>
    public const string Done = "done";

    /// <summary>Both scopes, in the order a rebuild walks them by default.</summary>
    public static readonly IReadOnlyList<string> All = [Completed, Incomplete];

    /// <summary>Why a replace that names only some scopes is refused.</summary>
    public const string ReplaceNeedsEveryScope =
        "A replace deletes every prepared row of the form, so it must rebuild both completed and incomplete submissions.";

    /// <summary>
    /// Whether the rebuild flattens again every row it deletes: a replace deletes all of the form's rows, so it must
    /// walk every scope, or readiness would report complete over the rows it left deleted.
    /// </summary>
    public static bool CoverTheRowsItDeletes(RebuildStart start) =>
        !start.Replace || All.All(start.Scopes.Contains);

    /// <summary>Whether <paramref name="scopes"/> names completed and/or incomplete, each once.</summary>
    public static bool AreValid(IReadOnlyList<string> scopes) =>
        scopes.All(All.Contains) && scopes.Distinct(StringComparer.Ordinal).Count() == scopes.Count;
}
