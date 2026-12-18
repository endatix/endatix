using System.Data.Common;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Quartz;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>When a job is next to be looked at: its row, and the time its row says the next attempt is due.</summary>
/// <param name="JobId">The job row.</param>
/// <param name="JobType">The row's job type.</param>
/// <param name="At">When the row says the next attempt is due; <see langword="null"/>, or a time past, is now.</param>
internal readonly record struct JobWakeup(long JobId, string JobType, DateTimeOffset? At = null);

/// <summary>
/// Tells the timer when to look at a job row. The row is the truth: every "when" — enqueue, a run-at time, a retry — is
/// written to the row's <c>NextAttemptAt</c> first, and its wake-up is then scheduled and committed in the
/// same transaction, so the row and its wake-up are visible together or not at all.
/// </summary>
/// <remarks>
/// The implementation owns the commit, so a timer that can enlist in the transaction (the scheduler's trigger store)
/// writes inside it, and one that cannot (a broker) commits first and then signals.
/// </remarks>
internal interface IJobWakeup
{
    /// <summary>
    /// Makes sure this node may schedule wake-ups and that its timer is ready, before the caller opens the
    /// transaction the wake-ups join, so neither holds a second connection while that transaction is open.
    /// </summary>
    /// <exception cref="InvalidOperationException">This node may not schedule wake-ups.</exception>
    Task PrepareAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Schedules the first wake-up of each newly inserted job in <paramref name="transaction"/>, then commits it.
    /// </summary>
    Task ScheduleAndCommitAsync(
        IDbContextTransaction transaction,
        IReadOnlyList<JobWakeup> wakeups,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves the wake-up of a job the timer already knows — the one whose attempt is ending — to
    /// <see cref="JobWakeup.At"/> in <paramref name="transaction"/>, then commits it. A time sooner than
    /// <see cref="BackgroundJobRetryPolicy.SoonestRetry"/> from now, on the timer's clock, is moved to that.
    /// </summary>
    Task RescheduleAndCommitAsync(
        IDbContextTransaction transaction,
        JobWakeup wakeup,
        CancellationToken cancellationToken);
}

/// <summary>The wake-up on the scheduler: one trigger per job, stored in the transaction that wrote the row.</summary>
internal sealed class QuartzJobWakeup(
    [FromKeyedServices(QuartzRegistration.SchedulerName)] ISchedulerFactory schedulerFactory,
    StoredDurableJobs durableJobs) : IJobWakeup
{
    // The factory refuses a node that may not store triggers lock-free (ReadCommittedSnapshotGatedSchedulerFactory),
    // whether its start was refused or is still deferred, and rebuilds a scheduler whose build failed. The scheduler
    // is built here, outside any enlistment: it refuses to be started for the first time inside one.
    public async Task PrepareAsync(CancellationToken cancellationToken) =>
        await schedulerFactory.GetScheduler(cancellationToken);

    public async Task ScheduleAndCommitAsync(
        IDbContextTransaction transaction,
        IReadOnlyList<JobWakeup> wakeups,
        CancellationToken cancellationToken)
    {
        // Already built by PrepareAsync, so this returns the factory's cached scheduler.
        var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
        var jobTypes = wakeups.Select(wakeup => wakeup.JobType).Distinct(StringComparer.Ordinal).ToList();

        // The enlistment flows with this async context only, so it is opened here, around both the scheduling
        // and the commit, and closed after the commit, when the scheduler is told about triggers it can see.
        using (scheduler.EnlistTransaction(transaction.GetDbTransaction()))
        {
            await durableJobs.EnsureAsync(scheduler, jobTypes, cancellationToken);
            await ScheduleEachAsync(scheduler, wakeups, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        durableJobs.Remember(jobTypes);
    }

    private async Task ScheduleEachAsync(IScheduler scheduler, IReadOnlyList<JobWakeup> wakeups, CancellationToken cancellationToken)
    {
        foreach (var wakeup in wakeups)
        {
            await durableJobs.ScheduleAsync(scheduler, TriggerFor(wakeup, scheduler.TimeProvider), cancellationToken);
        }
    }

    public async Task RescheduleAndCommitAsync(
        IDbContextTransaction transaction,
        JobWakeup wakeup,
        CancellationToken cancellationToken)
    {
        var scheduler = await schedulerFactory.GetScheduler(cancellationToken);
        var trigger = TriggerFor(wakeup with { At = KeepingRetryDistance(wakeup.At, scheduler.TimeProvider) }, scheduler.TimeProvider);
        using (scheduler.EnlistTransaction(transaction.GetDbTransaction()))
        {
            await RescheduleRestoringDurableJobAsync(scheduler, trigger, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
    }

    // The trigger being moved is still firing, and one that fired again before this firing completed would be deleted
    // by that completion. A write that took long, or an application clock behind the scheduler's, can leave the row's
    // time too close, so the scheduler's own clock sets the soonest time here.
    private static DateTimeOffset KeepingRetryDistance(DateTimeOffset? at, TimeProvider clock)
    {
        var soonest = clock.GetUtcNow() + BackgroundJobRetryPolicy.SoonestRetry;
        return at is { } due && due > soonest ? due : soonest;
    }

    // The durable job was stored when the job was enqueued, but can have been deleted since, with its trigger, while
    // the attempt ran; as enqueueing does, it is stored again rather than leaving the row to a re-fire.
    private async Task RescheduleRestoringDurableJobAsync(IScheduler scheduler, ITrigger trigger, CancellationToken cancellationToken)
    {
        try
        {
            await RescheduleOrStoreAsync(scheduler, trigger.Key, trigger);
        }
        // A failure the database reported is not a missing job, and its transaction may no longer take statements.
        catch (JobPersistenceException exception) when (!exception.HasCause(cause => cause is DbException))
        {
            if (!await durableJobs.StoreAgainIfMissingAsync(scheduler, trigger.JobKey, cancellationToken))
            {
                throw;
            }

            await RescheduleOrStoreAsync(scheduler, trigger.Key, trigger);
        }
    }

    /// <summary>
    /// Puts <paramref name="trigger"/> in the place of the trigger <paramref name="firing"/> that is firing now.
    /// </summary>
    /// <remarks>
    /// Rescheduling the firing trigger itself keeps it from being deleted when the firing completes. A firing trigger
    /// of another key, or one that is gone, deleted with its job, has nothing to reschedule, so the trigger is stored as
    /// a new one, which says why it cannot be when the job is gone too. It is not cancellable: the attempt it follows
    /// has ended, and a node stopping would leave that attempt's job with no trigger.
    /// </remarks>
    public static async Task RescheduleOrStoreAsync(IScheduler scheduler, TriggerKey firing, ITrigger trigger)
    {
        if (firing.Equals(trigger.Key) && await scheduler.RescheduleJob(firing, trigger, CancellationToken.None) is not null)
        {
            return;
        }

        await scheduler.ScheduleJob(trigger, ScheduleJobOptions.Replacing, CancellationToken.None);
    }

    // A time already past fires now, on the scheduler's clock, rather than as a misfire.
    private static ITrigger TriggerFor(JobWakeup wakeup, TimeProvider clock)
    {
        var at = wakeup.At is { } due && due > clock.GetUtcNow() ? due : (DateTimeOffset?)null;
        return QuartzRegistration.TriggerFor(new JobTriggerSpec(wakeup.JobId, wakeup.JobType, StartAt: at), clock);
    }
}
