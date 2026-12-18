using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Quartz;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>
/// The only scheduler job class. One durable scheduler job per job type points at it, and each trigger carries
/// the id of the job row it fires. It claims the row, runs the handler and records how the attempt ended; a re-fire
/// that carries the outcome of an attempt that finished records that outcome instead.
/// </summary>
/// <remarks>
/// <para>
/// Handlers never see this class or any scheduler type: everything scheduler-specific stays in the job wrapper —
/// this class, the firing it reads and the triggers it schedules — so replacing the scheduler rewrites the wrapper
/// and not the handlers.
/// </para>
/// <para>
/// Every write after the claim is fenced on the attempt the claim took, so a run that lost the job — to a
/// cancellation, or to a recovery on another node — changes nothing. The claim, the handler and the outcome each
/// run in a scope of their own, because a <c>DbContext</c> is neither thread-safe nor meant to be held for the
/// length of a job.
/// </para>
/// </remarks>
internal sealed class BackgroundJobExecution(
    JobFiringAdmission admission,
    JobAttemptClaimer claimer,
    JobHandlerRunner runner,
    JobOutcomeRecorder outcomes,
    UnrecordedJobRefire refire,
    IDateTimeProvider dateTimeProvider) : IJob
{
    /// <summary>The trigger data key that holds the job row's id.</summary>
    public const string JobIdKey = "jobId";

    /// <summary>
    /// The trigger data key that marks a firing scheduled to take the job over from a firing that left its row
    /// unsettled, so it re-claims a row left <c>Processing</c>, as a recovery would.
    /// </summary>
    public const string ReclaimKey = "reclaim";

    /// <summary>
    /// Runs one firing. It never throws to the scheduler: every retry runs on a trigger the wrapper schedules for
    /// the job, so a trigger stored with a scheduler retry policy, as earlier versions stored them, ends without
    /// that policy retrying it.
    /// </summary>
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        if (await admission.AdmitAsync(context) is not { } firing)
        {
            return;
        }

        await (firing.Unsaved is { } unsaved
            ? RecordUnsavedAsync(context, firing.Job, unsaved)
            : RunAttemptAsync(context, firing, cancellationToken));
    }

    private async Task RunAttemptAsync(IJobExecutionContext context, JobFiring firing, CancellationToken cancellationToken)
    {
        if (await ClaimAsync(context, firing, cancellationToken) is not { } attempt)
        {
            return;
        }

        var run = await runner.RunAsync(attempt, cancellationToken);
        await EndAttemptAsync(context, attempt, run);
    }

    /// <summary>
    /// Writes the outcome of an attempt that finished on an earlier firing, which could not write it, instead of
    /// claiming the row for another attempt; while it still cannot be written, the job is re-fired carrying it again,
    /// for as long as the database is away, and until the database has refused it
    /// <see cref="UnsavedOutcome.MaxRejections"/> times while up.
    /// </summary>
    private async Task RecordUnsavedAsync(IJobExecutionContext context, ReclaimableJob job, UnsavedOutcome unsaved)
    {
        var written = await outcomes.RecordUnsavedAsync(job, unsaved);
        await (written switch
        {
            OutcomeWrite.Unwritable => refire.RefireUnsavedAsync(context, job, unsaved),
            OutcomeWrite.Rejected => refire.RefireRejectedAsync(context, job, unsaved.Rejected()),
            OutcomeWrite.RowMovedOn when unsaved is { Write: AttemptRowWrite.Deferred, NextAttemptAt: { } until }
                => WakeAtDeferAsync(context, job, until),
            _ => Task.CompletedTask,
        });
    }

    // The defer may have committed on a try whose client was told it failed, moving the job's trigger to its time; the
    // re-fire carrying it then took that trigger's place, and is deleted once this firing completes. The trigger stored
    // here claims only a waiting row, so a row that moved on for another reason is left as it is.
    private Task<DateTimeOffset?> WakeAtDeferAsync(IJobExecutionContext context, ReclaimableJob job, DateTime deferredUntil)
    {
        var until = new DateTimeOffset(deferredUntil, TimeSpan.Zero);
        return refire.TryKeepAsync(
            context,
            new JobRefireTrigger(
                job.JobId,
                BackgroundJobRetryPolicy.SoonestRetry,
                (soonest, _) => QuartzRegistration.TriggerFor(
                    new JobTriggerSpec(job.JobId, job.JobType, until > soonest ? until : soonest))));
    }

    /// <summary>
    /// Claims the row the firing points at. The firing's trigger is the job's only one and is deleted once the
    /// firing completes, so a claim that fails re-fires the job rather than leaving it with nothing to run it.
    /// </summary>
    private async Task<ClaimedAttempt?> ClaimAsync(
        IJobExecutionContext context,
        JobFiring firing,
        CancellationToken cancellationToken)
    {
        try
        {
            return await claimer.ClaimAsync(firing, dateTimeProvider.UtcNow.UtcDateTime, cancellationToken);
        }
        catch (Exception exception) // Any failure: whatever it was, the job would be left without a trigger.
        {
            await refire.RefireUnclaimedAsync(context, firing.Job, exception);
            return null;
        }
    }

    /// <summary>
    /// Records how the attempt ended, and re-fires the job when nothing could be recorded, carrying the outcome the
    /// handler decided, if it decided one. A retry or a defer writes the row and moves the job's wake-up in one
    /// transaction, so when either cannot be written, neither is, and the row stays <c>Processing</c> for the re-fire
    /// to take over.
    /// </summary>
    private async Task EndAttemptAsync(IJobExecutionContext context, ClaimedAttempt attempt, HandlerRun ran)
    {
        var run = RetryIfDeferredToThePast(ran);
        var write = AttemptDecision.Decide(run.End, attempt.Job.SpentAttempts, attempt.Policy.MaxAttempts);
        var ending = new AttemptEnding(write, run, NextAttemptAt(attempt, run.Outcome));
        var recorded = await outcomes.RecordAsync(attempt, ending);
        if (recorded.Written is OutcomeWrite.Unwritable)
        {
            await refire.RefireAsync(context, attempt, recorded.Unsaved);
        }
    }

    // A defer gives its attempt back only to wait for a time to come: one to now or a time past would run again at once
    // and never spend an attempt, so it counts as a retry with no time, which spends one and can dead-letter.
    private HandlerRun RetryIfDeferredToThePast(HandlerRun run) =>
        run is { End: AttemptEnd.Deferred, Outcome: JobOutcome.Defer defer } && defer.Until <= dateTimeProvider.UtcNow
            ? run with { End = AttemptEnd.RetryRequested, Outcome = new JobOutcome.Retry() }
            : run;

    private DateTime NextAttemptAt(ClaimedAttempt attempt, JobOutcome? outcome) => outcome switch
    {
        JobOutcome.Retry { At: { } at } => at.UtcDateTime,
        JobOutcome.Defer defer => defer.Until.UtcDateTime,
        _ => BackgroundJobRetryPolicy.NextAttemptAt(
            attempt.Job.SpentAttempts, dateTimeProvider.UtcNow.UtcDateTime, attempt.Policy),
    };
}
