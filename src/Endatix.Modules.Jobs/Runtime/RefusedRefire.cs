using Endatix.Core.Abstractions.BackgroundJobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>
/// Decides when a firing stops trying to store a re-fire the running scheduler refuses. A refusal the database caused
/// is tried until it lands. Any other is tried <see cref="MaxRefusals"/> times, and then the firing settles the row
/// itself, so a refusal that will not clear does not hold a worker of its job type's cap for good.
/// </summary>
/// <remarks>
/// <para>
/// A re-fire that carries the outcome of an attempt that finished settles the row by writing that outcome, as its
/// firing would have, fenced on that attempt: dead-lettering it would end a job whose work is done. Any other re-fire
/// dead-letters the row, and so does one whose outcome the database has refused <see cref="UnsavedOutcome.MaxRejections"/>
/// times while up, counting the refusals of the firings that carried it before.
/// </para>
/// <para>
/// The first such refusal also looks for the job type's durable job, which an operator can delete, and stores it again
/// if it is gone: a trigger whose job is missing is refused every time.
/// </para>
/// </remarks>
internal sealed class RefusedRefire(
    StoredDurableJobs durableJobs,
    IServiceScopeFactory scopeFactory,
    JobTypePolicies policies,
    JobLifecycleMetrics metrics,
    JobOutcomeRecorder outcomes,
    ILogger<RefusedRefire> logger)
{
    /// <summary>
    /// How many refusals the database did not cause a firing takes before it gives up. The second try follows a
    /// durable job stored again, the third covers a refusal that clears by itself, and with the store backoff the
    /// worker is freed about a second and a half after the first.
    /// </summary>
    internal const int MaxRefusals = 3;

    // Reads the row a dead-letter expects, or null when the row is not one to dead-letter.
    private delegate Task<UnfinishedRow?> SeenRowRead(IBackgroundJobStateRepository repository);

    /// <summary>Whether <paramref name="failure"/> came from the database rather than from the scheduler itself.</summary>
    /// <remarks>
    /// Every outage <see cref="DatabaseFailures.IsOutage"/> names counts, as the outcome recorder's does, and so does
    /// any other failure the driver reports: a trigger store has no row read to tell a refusal from an outage the codes
    /// miss, so it keeps trying. The scheduler wraps the driver's exception in the one it throws. Anything else is the
    /// scheduler refusing the trigger, and storing it again changes nothing. That includes an <see cref="IOException"/>
    /// on its own, which is the scheduler failing to serialize the trigger's data.
    /// </remarks>
    public static bool IsTransient(Exception failure) => DatabaseFailures.IsFromDatabase(failure);

    /// <summary>
    /// Counts <paramref name="refusal"/> against <paramref name="unstored"/>, and returns whether the firing stops
    /// trying: once the row is settled, or has moved on and no longer needs the trigger.
    /// </summary>
    public async Task<bool> GiveUpAsync(RefireRefusal refusal, UnstoredTrigger unstored)
    {
        if (IsTransient(refusal.Failure))
        {
            return false;
        }

        unstored.RecordRefusal();
        if (unstored.Refusals == 1 && await TryStoreDurableJobAgainAsync(refusal))
        {
            return false;
        }

        return unstored.Refusals >= MaxRefusals && await TrySettleAsync(refusal, unstored);
    }

    private Task<bool> TrySettleAsync(RefireRefusal refusal, UnstoredTrigger unstored) =>
        unstored.Carried is { } unsaved
            ? TryRecordCarriedAsync(refusal, unsaved, unstored)
            : TryDeadLetterAsync(refusal, unstored.Refusals);

    // Returns false, keeping the firing open, only when the write failed: the outcome then still needs the trigger to
    // carry it. The recorder counts the attempt's end when its write lands, and logs a row that has moved on.
    private async Task<bool> TryRecordCarriedAsync(RefireRefusal refusal, UnsavedOutcome unsaved, UnstoredTrigger unstored)
    {
        var job = new ReclaimableJob(refusal.Again.JobId, refusal.JobKey.Name);
        var written = await outcomes.RecordUnsavedAsync(job, unsaved);
        switch (written.Written)
        {
            case OutcomeWrite.Unwritable:
                ReportCarriedUnwritable(job.JobId);
                return false;
            case OutcomeWrite.Rejected:
                return await SettleRejectedAsync(refusal, unsaved.Rejected(), unstored);
            case OutcomeWrite.Landed:
                ReportCarriedWritten(refusal, unsaved, unstored.Refusals);
                return true;
            case OutcomeWrite.DeferAlreadyWritten when written.Waiting is { } waiting:
                return await TryWakeOrDeadLetterAsync(refusal, waiting, unstored.Refusals);
            default:
                return true;
        }
    }

    // A refusal while the database is up is counted on the outcome, as a re-fire counts it, so an outage whose code is
    // not known is ridden out here too. Once the outcome is spent, its write will not land however long the firing
    // waits, so the row is dead-lettered, fenced on the outcome's attempt, as a re-fire carrying nothing is. A defer
    // gives its attempt back even so, so a job that only deferred shows none spent.
    private async Task<bool> SettleRejectedAsync(RefireRefusal refusal, UnsavedOutcome rejected, UnstoredTrigger unstored)
    {
        if (!rejected.IsSpent)
        {
            ReportCarriedRejected(refusal.Again.JobId, rejected);
            unstored.CarryRejected(rejected);
            return false;
        }

        ReportCarriedSpent(refusal.Again.JobId, rejected);
        return rejected.Write is AttemptRowWrite.Deferred
            ? await TryDeadLetterAsync(refusal, unstored.Refusals, repository => DeferredRowAsync(repository, refusal, rejected.Attempt))
            : await TryDeadLetterAsync(refusal, unstored.Refusals);
    }

    // The trigger this firing keeps being refused carries the defer; the job's plain trigger may still be stored. If it
    // is refused too, the row is dead-lettered, as a job with no trigger the scheduler will take is, rather than left
    // waiting with nothing to wake it.
    private async Task<bool> TryWakeOrDeadLetterAsync(RefireRefusal refusal, DeferredWait deferred, int refusals)
    {
        var wake = new ReclaimableJob(refusal.Again.JobId, refusal.JobKey.Name).WakeAtDefer(deferred);
        return await TryWakeAtDeferAsync(refusal, wake) switch
        {
            true => true,
            false => await TryDeadLetterAsync(refusal with { Again = wake }, refusals),
            null => false,
        };
    }

    // Whether the trigger was stored; null when the database failed it or the scheduler is stopping, so the firing stays
    // open, as it does for any such store, to try again or to be recovered by the next node.
    private async Task<bool?> TryWakeAtDeferAsync(RefireRefusal refusal, JobRefireTrigger wake)
    {
        var trigger = wake.TriggerAt(new DateTimeOffset(refusal.RefusedAt, TimeSpan.Zero).Add(wake.Delay), null);
        try
        {
            await QuartzJobWakeup.RescheduleOrStoreAsync(refusal.Scheduler, trigger.Key, trigger);
            return true;
        }
        catch (Exception exception) // Any failure: whatever it was, the job has no trigger.
        {
            logger.LogWarning(exception, "Background job {JobId} could not be woken at the time its defer set", wake.JobId);
            return IsTransient(exception) || IsStopping(refusal.Scheduler) ? null : false;
        }
    }

    private void ReportCarriedUnwritable(long jobId) =>
        logger.LogError(
            "Background job {JobId} could not record the outcome its refused re-fire carried; its firing stays open and the trigger is tried again",
            jobId);

    private void ReportCarriedWritten(RefireRefusal refusal, UnsavedOutcome unsaved, int refusals) =>
        logger.LogError(
            refusal.Failure,
            "Background job {JobId} could not be re-fired: the scheduler refused its trigger {Refusals} times for a reason other than the database, so the firing wrote the {Outcome} outcome of attempt {Attempt} that the trigger carried itself, fenced on that attempt",
            refusal.Again.JobId,
            refusals,
            unsaved.Write,
            unsaved.Attempt);

    private void ReportCarriedRejected(long jobId, UnsavedOutcome rejected) =>
        logger.LogWarning(
            "Background job {JobId} could not record the {Outcome} outcome of attempt {Attempt} that its refused re-fire carried: the database refused the write ({Rejections} of {MaxRejections}); its firing stays open and the trigger is tried again",
            jobId,
            rejected.Write,
            rejected.Attempt,
            rejected.Rejections,
            UnsavedOutcome.MaxRejections);

    private void ReportCarriedSpent(long jobId, UnsavedOutcome rejected) =>
        logger.LogError(
            "Background job {JobId} could not record the {Outcome} outcome of attempt {Attempt} that its refused re-fire carried: the database refused the write {Rejections} times, so the firing dead-letters the job instead if its row is still at that attempt",
            jobId,
            rejected.Write,
            rejected.Attempt,
            rejected.Rejections);

    private async Task<bool> TryStoreDurableJobAgainAsync(RefireRefusal refusal)
    {
        if (!await StoreDurableJobIfMissingAsync(refusal))
        {
            return false;
        }

        logger.LogWarning(
            "The durable job of background job type {JobType} was missing and was stored again, so background job {JobId} can be re-fired",
            refusal.JobKey.Name,
            refusal.Again.JobId);
        return true;
    }

    private async Task<bool> StoreDurableJobIfMissingAsync(RefireRefusal refusal)
    {
        try
        {
            return await durableJobs.StoreAgainIfMissingAsync(refusal.Scheduler, refusal.JobKey, CancellationToken.None);
        }
        catch (Exception exception) // Only the check failed; the refusal is counted all the same.
        {
            logger.LogWarning(exception, "Looking for the durable job of background job type {JobType} failed", refusal.JobKey.Name);
            return false;
        }
    }

    private Task<bool> TryDeadLetterAsync(RefireRefusal refusal, int refusals) =>
        TryDeadLetterAsync(
            refusal,
            refusals,
            refusal.Again.WaitingFor is { } deferred
                ? repository => WaitingRowAsync(repository, new ReclaimableJob(refusal.Again.JobId, refusal.JobKey.Name), deferred)
                : repository => SeenRowAsync(repository, refusal));

    // Returns false, keeping the firing open, only when the write failed: the row then still needs the trigger. Calling
    // the dead-letter handlers never throws, so it cannot be taken for a failed write.
    private async Task<bool> TryDeadLetterAsync(RefireRefusal refusal, int refusals, SeenRowRead seenRow)
    {
        try
        {
            var deadLettered = await scopeFactory.WithStateRepositoryAsync(repository => DeadLetterAsync(repository, refusal, seenRow));
            ReportGivenUp(refusal, refusals, deadLettered);
            if (deadLettered)
            {
                await scopeFactory.NotifyDeadLetteredAsync(new ReclaimableJob(refusal.Again.JobId, refusal.JobKey.Name), logger);
            }

            return true;
        }
        catch (Exception writeFailure)
        {
            logger.LogError(writeFailure, DEAD_LETTER_FAILED, refusal.Again.JobId);
            return false;
        }
    }

    private const string DEAD_LETTER_FAILED =
        "Background job {JobId} could not be dead-lettered after its re-fire was refused; its firing stays open and the trigger is tried again";

    private async Task<bool> DeadLetterAsync(IBackgroundJobStateRepository repository, RefireRefusal refusal, SeenRowRead seenRow)
    {
        if (await seenRow(repository) is not { } seen)
        {
            return false;
        }

        var retention = policies.For(seen.Job.JobType).Retention;
        var failure = new AttemptFailure(BackgroundJobMessages.RefireRefused, refusal.RefusedAt, retention);
        return await repository.TryDeadLetterAsync(seen, failure);
    }

    // A firing that claimed the row expects it at that attempt; any other expects the row as it reads it, unfinished.
    private static async Task<UnfinishedRow?> SeenRowAsync(IBackgroundJobStateRepository repository, RefireRefusal refusal)
    {
        var again = refusal.Again;
        var job = new ReclaimableJob(again.JobId, refusal.JobKey.Name);
        if (again.ClaimedAttempt is { } attempt)
        {
            return new UnfinishedRow(job, JobStatus.Processing, attempt);
        }

        return await repository.ReadAttemptAsync(again.JobId) is { Status: JobStatus.Pending or JobStatus.Retrying or JobStatus.Processing } row
            ? new UnfinishedRow(job, row.Status, row.AttemptCount)
            : null;
    }

    // Only the deferring attempt's own row counts the defer: a row a newer attempt holds is dead-lettered as it reads.
    private static async Task<UnfinishedRow?> DeferredRowAsync(
        IBackgroundJobStateRepository repository, RefireRefusal refusal, int deferredAttempt) =>
        await SeenRowAsync(repository, refusal) is { } seen ? seen with { Deferred = seen.AttemptCount == deferredAttempt } : null;

    // A store refused because the scheduler is stopping is held, as any refusal while it stops is, so the next node
    // recovers the firing rather than this one settling the row.
    private static bool IsStopping(IScheduler scheduler) =>
        scheduler.Status is SchedulerStatus.ShuttingDown or SchedulerStatus.Shutdown;

    // A trigger that wakes a defer dead-letters the row only while it waits on that defer: a row a newer attempt has
    // moved on, even to waiting again, is that attempt's to settle.
    private static async Task<UnfinishedRow?> WaitingRowAsync(
        IBackgroundJobStateRepository repository, ReclaimableJob job, DeferredWait deferred) =>
        await repository.ReadAttemptAsync(job.JobId) is { } row && deferred.IsWaitedOnBy(row)
            ? new UnfinishedRow(job, row.Status, row.AttemptCount)
            : null;

    private void ReportGivenUp(RefireRefusal refusal, int refusals, bool deadLettered)
    {
        if (!deadLettered)
        {
            logger.LogWarning(
                refusal.Failure,
                "Background job {JobId} could not be re-fired, but its row had moved on and was left as it is",
                refusal.Again.JobId);
            return;
        }

        metrics.Record(JobLifecycleEvent.DeadLettered, refusal.JobKey.Name);
        logger.LogError(
            refusal.Failure,
            "Background job {JobId} could not be re-fired: the scheduler refused its trigger {Refusals} times for a reason other than the database, so the job was dead-lettered",
            refusal.Again.JobId,
            refusals);
    }
}

/// <summary>A re-fire the running scheduler refused: whose, for which durable job, why, and when.</summary>
internal sealed record RefireRefusal(
    IScheduler Scheduler,
    JobRefireTrigger Again,
    JobKey JobKey,
    Exception Failure,
    DateTime RefusedAt);
