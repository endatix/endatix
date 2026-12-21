using Endatix.Core.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>
/// The fenced write that ends an attempt, tried again a few times while it throws, and whether a write that kept
/// throwing was refused by a database that answered rather than lost to an outage.
/// </summary>
internal sealed class OutcomeRowWriter(
    IServiceScopeFactory scopeFactory,
    JobsShutdownSignal shutdownSignal,
    OutcomeWriteRetries retries,
    ILogger<OutcomeRowWriter> logger)
{
    // Returns the last try: how it went, or, when the write could not be made, what that try threw. A dead-letter that
    // landed then calls the job type's dead-letter handlers, once, outside the tries.
    public async Task<WriteTry> WriteWithRetriesAsync(OutcomeWritePlan plan)
    {
        var tried = await TryWriteAsync(plan);
        if (tried.Written is OutcomeWrite.Landed && plan.Write is AttemptRowWrite.DeadLettered)
        {
            await scopeFactory.NotifyDeadLetteredAsync(plan.Attempt.Ref.Job, logger);
        }

        return tried;
    }

    private async Task<WriteTry> TryWriteAsync(OutcomeWritePlan plan)
    {
        var tried = default(WriteTry);
        for (var retry = 0; retry < retries.Tries; retry++)
        {
            tried = await WriteOnceAsync(plan);
            if (tried.Failure is null || !await WaitToRetryAsync(plan, tried.Failure, retry))
            {
                return tried;
            }
        }

        return tried;
    }

    private async Task<WriteTry> WriteOnceAsync(OutcomeWritePlan plan)
    {
        try
        {
            return new WriteTry(await WriteAsync(plan) ? OutcomeWrite.Landed : RowMovedOn(plan), null);
        }
        catch (Exception exception)
        {
            return new WriteTry(OutcomeWrite.Unwritable, exception);
        }
    }

    private OutcomeWrite RowMovedOn(OutcomeWritePlan plan)
    {
        logger.LogWarning(
            "Background job {JobId} ended attempt {Attempt} as {Outcome}, but the row had moved on and was left as it is",
            plan.Attempt.Ref.JobId,
            plan.Attempt.Ref.AttemptCount,
            plan.Outcome);
        return OutcomeWrite.RowMovedOn;
    }

    // Logs the failed try, and waits for the next one unless that was the last try or the host is shutting down.
    private async Task<bool> WaitToRetryAsync(OutcomeWritePlan plan, Exception failure, int retry)
    {
        var attempt = plan.Attempt.Ref;
        if (retry == retries.Delays.Count || shutdownSignal.IsRaised)
        {
            logger.LogError(
                failure, "Recording {Outcome} for background job {JobId} attempt {Attempt} failed", plan.Outcome, attempt.JobId, attempt.AttemptCount);
            return false;
        }

        logger.LogWarning(
            failure,
            "Recording {Outcome} for background job {JobId} attempt {Attempt} failed; trying again",
            plan.Outcome,
            attempt.JobId,
            attempt.AttemptCount);
        return await DelayUnlessShuttingDownAsync(retries.Delays[retry]);
    }

    private async Task<bool> DelayUnlessShuttingDownAsync(TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, shutdownSignal.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    // Not the scheduler's token: an attempt that has already run has to be able to say how it ended.
    private Task<bool> WriteAsync(OutcomeWritePlan plan) =>
        plan.SchedulesNextAttempt
            ? WriteAndWakeAsync(plan)
            : scopeFactory.WithStateRepositoryAsync(repository => WriteEndAsync(repository, plan));

    private static Task<bool> WriteEndAsync(IBackgroundJobStateRepository repository, OutcomeWritePlan plan) =>
        plan.Write switch
        {
            AttemptRowWrite.Completed => repository.TryCompleteAsync(plan.Attempt.Ref, plan.Finish, CancellationToken.None),
            AttemptRowWrite.Failed => repository.TryFailAsync(plan.Attempt.Ref, plan.Failure, CancellationToken.None),
            // Retrying and Deferred are written by WriteAndWakeAsync, so the failed attempt recorded here is the last.
            _ => repository.RecordFailedAttemptAsync(plan.Attempt.Ref, plan.RetryableFailure, CancellationToken.None),
        };

    // The row says when the next attempt is due, and its wake-up is moved to that time in the same transaction, so a
    // row waiting for an attempt always has a wake-up and a wake-up never fires a row that did not change. A write
    // that did not land rolls back with the transaction and schedules nothing.
    private async Task<bool> WriteAndWakeAsync(OutcomeWritePlan planned)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var wakeup = scope.ServiceProvider.GetRequiredService<IJobWakeup>();
        var repository = scope.ServiceProvider.GetRequiredService<IBackgroundJobStateRepository>();
        await wakeup.PrepareAsync(CancellationToken.None);
        await using var transaction = await repository.BeginTransactionAsync(CancellationToken.None);
        // Timed once the connection is held, so a wait for one does not eat into the retry's distance.
        var plan = planned.KeepingRetryDistance(scope.ServiceProvider.GetRequiredService<IDateTimeProvider>().UtcNow.UtcDateTime);
        if (!await WriteNextAttemptAsync(repository, plan))
        {
            return false;
        }

        var at = new DateTimeOffset(plan.NextAttemptAt, TimeSpan.Zero);
        await wakeup.RescheduleAndCommitAsync(
            transaction, new JobWakeup(plan.Attempt.Ref.JobId, plan.Attempt.JobType, at), CancellationToken.None);
        return true;
    }

    private static Task<bool> WriteNextAttemptAsync(IBackgroundJobStateRepository repository, OutcomeWritePlan plan) =>
        plan.Write is AttemptRowWrite.Deferred
            ? repository.TryDeferAsync(plan.Attempt.Ref, plan.NextAttemptAt, CancellationToken.None)
            : repository.RecordFailedAttemptAsync(plan.Attempt.Ref, plan.RetryableFailure, CancellationToken.None);

    /// <summary>
    /// Whether a write that kept throwing with <paramref name="failure"/> was refused by a database that is up — by a
    /// constraint or a trigger, say — which trying again does not clear, rather than lost to an outage, which does.
    /// </summary>
    /// <remarks>
    /// A failure <see cref="DatabaseFailures.IsOutage"/> names — a timeout, a deadlock, a failover, a stopping server,
    /// a lost connection — is an outage, and so is any failure once the host is stopping. Anything else is told apart
    /// by reading the job's row: a read that lands means the database answered. No list of codes is complete, so the
    /// read is what keeps an outage it misses from counting.
    /// </remarks>
    public async Task<bool> IsRejectedAsync(long jobId, Exception failure)
    {
        if (shutdownSignal.IsRaised || DatabaseFailures.IsOutage(failure))
        {
            return false;
        }

        try
        {
            await scopeFactory.WithStateRepositoryAsync(repository => repository.ReadAttemptAsync(jobId, CancellationToken.None));
            return true;
        }
        catch (Exception readFailure) // Any failure: the database did not answer, so the write is not judged by it.
        {
            LogUnread(jobId, readFailure);
            return false;
        }
    }

    /// <summary>
    /// Whether a carried outcome whose write found the row moved on was a defer that had already landed, which leaves
    /// the row waiting at its attempt and time, rather than a row a newer attempt has moved on. A read that fails makes
    /// the outcome <see cref="OutcomeWrite.Unwritable"/>, so it is carried again rather than judged without the row.
    /// </summary>
    public Task<CarriedWrite> MovedOnOrDeferWrittenAsync(long jobId, UnsavedOutcome unsaved) =>
        unsaved.Write is AttemptRowWrite.Deferred
            ? DeferWrittenOrMovedOnAsync(jobId, unsaved.Attempt)
            : Task.FromResult(new CarriedWrite(OutcomeWrite.RowMovedOn));

    private async Task<CarriedWrite> DeferWrittenOrMovedOnAsync(long jobId, int deferredAttempt)
    {
        try
        {
            var row = await scopeFactory.WithStateRepositoryAsync(
                repository => repository.ReadAttemptAsync(jobId, CancellationToken.None));
            return DeferredWait.LeftBy(deferredAttempt, row) is { } waiting
                ? new CarriedWrite(OutcomeWrite.DeferAlreadyWritten, waiting)
                : new CarriedWrite(OutcomeWrite.RowMovedOn);
        }
        catch (Exception readFailure) // Any failure: the row is not known, so the defer is not judged by it.
        {
            LogUnread(jobId, readFailure);
            return new CarriedWrite(OutcomeWrite.Unwritable);
        }
    }

    // Nothing is boxed for a log that is off (CA1873).
    private void LogUnread(long jobId, Exception readFailure)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(readFailure, "Background job {JobId} could not be read to judge its outcome write", jobId);
        }
    }
}

/// <summary>One try at the write: how it went, or what it threw.</summary>
internal readonly record struct WriteTry(OutcomeWrite Written, Exception? Failure);

/// <summary>The write that ends an attempt, with everything each try at it needs.</summary>
internal sealed record OutcomeWritePlan(
    EndedAttempt Attempt,
    AttemptRowWrite Write,
    string? ErrorMessage,
    DateTime EndedAt,
    DateTime NextAttemptAt = default)
{
    public JobAttemptOutcome Outcome => Write switch
    {
        AttemptRowWrite.Completed => JobAttemptOutcome.Completed,
        AttemptRowWrite.Failed => JobAttemptOutcome.Failed,
        AttemptRowWrite.Retrying => JobAttemptOutcome.RetryScheduled,
        AttemptRowWrite.Deferred => JobAttemptOutcome.Deferred,
        _ => JobAttemptOutcome.DeadLettered,
    };

    public JobFinish Finish => new(EndedAt, Attempt.Policy.Retention);

    public AttemptFailure Failure => new(ErrorMessage!, EndedAt, Attempt.Policy.Retention);

    public RetryableFailure RetryableFailure =>
        new(Failure, Attempt.Policy.MaxAttempts, NextAttemptAt, Attempt.DeferCount);

    /// <summary>Whether the write schedules the job's next attempt, which its wake-up then has to be told of.</summary>
    public bool SchedulesNextAttempt => Write is AttemptRowWrite.Retrying or AttemptRowWrite.Deferred;

    /// <summary>
    /// This plan as tried at <paramref name="utcNow"/>: its next attempt, a retry or a defer, is moved
    /// on when slow tries took it closer than <see cref="BackgroundJobRetryPolicy.SoonestRetry"/>.
    /// </summary>
    public OutcomeWritePlan KeepingRetryDistance(DateTime utcNow) =>
        this with { NextAttemptAt = BackgroundJobRetryPolicy.RetryAt(new DateTimeOffset(NextAttemptAt, TimeSpan.Zero), utcNow) };

    /// <summary>The outcome for a re-fire to write, when the handler decided it.</summary>
    public UnsavedOutcome? Unsaved => UnsavedOutcome.Carries(Write)
        ? new UnsavedOutcome(Attempt.Ref.AttemptCount, Write, ErrorMessage, Attempt.ClaimedAt, EndedAt)
        {
            NextAttemptAt = DeferredUntil,
        }
        : null;

    // Only a defer carries its time: any other carried outcome finishes the job.
    private DateTime? DeferredUntil => Write is AttemptRowWrite.Deferred ? NextAttemptAt : null;
}

/// <summary>How long the writer waits before each further try at an outcome write that failed.</summary>
internal sealed record OutcomeWriteRetries(IReadOnlyList<TimeSpan> Delays)
{
    public static readonly OutcomeWriteRetries Default =
        new([TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)]);

    /// <summary>Every try at one write: a first, then one more after each delay.</summary>
    public int Tries => Delays.Count + 1;
}
