using System.Diagnostics;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Data;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.FlattenedSubmission;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Reporting.Features.Rebuilds;

/// <summary>One run of one rebuild, addressed in its tenant and form.</summary>
public sealed record RebuildRef(long TenantId, long FormId, long RebuildId, int Run);

/// <summary>
/// Runs one run of a rebuild to its end, one page per scope and transaction, saving the cursor and counts after each
/// page. Safe to run again: a crash redoes at most the page whose save it lost, and a forced flatten is idempotent per
/// claim. A run that finds its rebuild finished, moved, or resumed past it stops with success. Any exception is left
/// for the job to retry.
/// </summary>
/// <remarks>
/// Every query names the rebuild's tenant: a job runs without a request, where the ambient tenant filter lets every
/// tenant's rows through.
/// </remarks>
internal sealed class RebuildRun(IServiceScopeFactory scopes, IDateTimeProvider clock, ILogger<RebuildRun> logger)
{
    public const int PageSize = 100;

    /// <param name="target">The run.</param>
    /// <param name="attempt">
    /// Names this attempt for support when no trace is being recorded, such as a job's id and attempt.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<Result> RunAsync(RebuildRef target, string? attempt, CancellationToken cancellationToken)
    {
        while (await StepAsync(target, attempt, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return Result.Success();
    }

    /// <summary>
    /// Ends a run nothing will continue, such as one its request left: the rebuild stops and may resume. A rebuild that
    /// is finished, or on another run, is left as it is.
    /// </summary>
    public async Task StopIfRunningAsync(RebuildRef target, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = Db(scope);
        if (await LoadAsync(db, target, cancellationToken) is { } rebuild)
        {
            rebuild.Stop(Now, Activity.Current?.Id);
            await db.SaveUnlessMovedAsync(cancellationToken);
        }
    }

    // Runs one page, its scope's end, or the finish, in a scope of its own. False when the run is over, which is also
    // when a sweep that stopped the rebuild, or a resume, moved it first.
    private async Task<bool> StepAsync(RebuildRef target, string? attempt, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = Db(scope);
        if (await LoadAsync(db, target, cancellationToken) is not { } rebuild)
        {
            return false;
        }

        rebuild.BeginRunning(Now);
        if (rebuild.Scope == ReportingRebuildScopes.Done)
        {
            rebuild.Finish(Activity.Current?.Id ?? attempt, Now);
            await SaveFinishedAsync(db, rebuild, cancellationToken);
            return false;
        }

        await RunPageAsync(rebuild, cancellationToken);
        return await db.SaveUnlessMovedAsync(cancellationToken);
    }

    private async Task SaveFinishedAsync(ReportingDbContextBase db, ReportingRebuild rebuild, CancellationToken cancellationToken)
    {
        if (await db.SaveUnlessMovedAsync(cancellationToken))
        {
            LogFinished(rebuild);
        }
    }

    // The scope's next page; after its last page, the retry of the scope's failed submissions. The flatten pipeline saves
    // through its own scope's context, never the one tracking the rebuild, so a save or a rollback of its own can neither
    // write the rebuild's state early nor leave that context believing it was written.
    private async Task RunPageAsync(ReportingRebuild rebuild, CancellationToken cancellationToken)
    {
        await using var pageScope = scopes.CreateAsyncScope();
        var services = pageScope.ServiceProvider;
        var page = await BackfillPageAsync(services, rebuild, cancellationToken);
        if (rebuild.RecordPage(page, Now))
        {
            rebuild.EndScope(await RetryAsync(services, rebuild, cancellationToken), Now);
        }
    }

    private static async Task<RebuildPage> BackfillPageAsync(
        IServiceProvider services,
        ReportingRebuild rebuild,
        CancellationToken cancellationToken)
    {
        var backfill = services.GetRequiredService<ISubmissionBackfillProcessor>();
        var result = await backfill.BackfillFormAsync(
            rebuild.TenantId,
            rebuild.FormId,
            new SubmissionBackfillOptions(PageSize, rebuild.Cursor, rebuild.Force, CompletionOf(rebuild.Scope)),
            cancellationToken);
        return new RebuildPage(
            result.Processed,
            result.Skipped,
            result.FailedSubmissionIds,
            result.HasMore ? result.NextAfterSubmissionId : null);
    }

    // Each of the scope's failed submissions once more, with a fresh claim, now that competing work had its turn.
    private static async Task<RebuildRetry> RetryAsync(
        IServiceProvider services,
        ReportingRebuild rebuild,
        CancellationToken cancellationToken)
    {
        var retry = new SubmissionRetry(services, rebuild);
        foreach (var submissionId in rebuild.PendingRetryIds)
        {
            await retry.RetryOneAsync(submissionId, cancellationToken);
        }

        return retry.Outcome;
    }

    private static SubmissionBackfillCompletion CompletionOf(string scope) =>
        scope == ReportingRebuildScopes.Incomplete
            ? SubmissionBackfillCompletion.Incomplete
            : SubmissionBackfillCompletion.Completed;

    // Null when the rebuild is finished, or the job is a run the rebuild has resumed past.
    private static Task<ReportingRebuild?> LoadAsync(
        ReportingDbContextBase db,
        RebuildRef target,
        CancellationToken cancellationToken) =>
        db.ReportingRebuilds.SingleOrDefaultAsync(
            rebuild => rebuild.Id == target.RebuildId
                && rebuild.TenantId == target.TenantId
                && rebuild.Run == target.Run
                && ReportingRebuildStatus.Unfinished.Contains(rebuild.Status),
            cancellationToken);

    private static ReportingDbContextBase Db(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<ReportingDbContextBase>();

    private DateTime Now => clock.Now.UtcDateTime;

    private void LogFinished(ReportingRebuild rebuild)
    {
        if (!logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        logger.LogInformation(
            "Reporting rebuild {RebuildId} of form {FormId} ended {Status}: {Processed} processed, {Failed} failed",
            rebuild.Id,
            rebuild.FormId,
            rebuild.Status,
            rebuild.Processed,
            rebuild.FailedCount);
    }

    /// <summary>Retries failed submissions one at a time and counts what became of each.</summary>
    private sealed class SubmissionRetry(IServiceProvider services, ReportingRebuild rebuild)
    {
        private readonly List<long> _stillFailed = [];
        private int _repaired;
        private int _gone;

        public RebuildRetry Outcome => new(_repaired, _gone, _stillFailed);

        public async Task RetryOneAsync(long submissionId, CancellationToken cancellationToken)
        {
            switch (await OutcomeAsync(new(rebuild.TenantId, rebuild.FormId, submissionId), cancellationToken))
            {
                case RetryOutcome.Repaired:
                    _repaired++;
                    break;
                case RetryOutcome.Gone:
                    _gone++;
                    break;
                default:
                    _stillFailed.Add(submissionId);
                    break;
            }
        }

        private async Task<RetryOutcome> OutcomeAsync(FlattenedSubmissionKey key, CancellationToken cancellationToken)
        {
            try
            {
                if (await Flattening.TryBackfillAsync(key, rebuild.Scope == ReportingRebuildScopes.Incomplete, cancellationToken))
                {
                    return RetryOutcome.Repaired;
                }

                // As a page does: without force, a competing flatten that published the row leaves nothing to do.
                return !rebuild.Force || await IsDeletedAsync(key, cancellationToken) ? RetryOutcome.Gone : RetryOutcome.Failed;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return RetryOutcome.Failed;
            }
        }

        private ISubmissionFlatteningProcessor Flattening => services.GetRequiredService<ISubmissionFlatteningProcessor>();

        // A submission deleted meanwhile no longer needs a row, so it does not fail the rebuild.
        private async Task<bool> IsDeletedAsync(FlattenedSubmissionKey key, CancellationToken cancellationToken)
        {
            var submissions = services.GetRequiredService<IRepository<Submission>>();
            var state = await submissions.SingleOrDefaultAsync(
                new SubmissionDeletionStateSpec(key.TenantId, key.SubmissionId),
                cancellationToken);
            return state?.IsDeletedIn(key.FormId) == true;
        }

        private enum RetryOutcome
        {
            Repaired,
            Gone,
            Failed,
        }
    }
}
