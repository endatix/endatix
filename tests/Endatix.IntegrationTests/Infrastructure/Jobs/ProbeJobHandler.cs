using System.Collections.Concurrent;
using System.Diagnostics;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;

namespace Endatix.IntegrationTests.Infrastructure.Jobs;

/// <summary>
/// The payload of <see cref="ProbeJobHandler"/>: which behaviour the handler plays for this job, and for one that
/// returns a time, how many seconds from now.
/// </summary>
internal sealed record ProbePayload(string Behaviour = ProbeBehaviours.Succeed, int Seconds = 0) : IBackgroundJobPayload
{
    public static string JobType => "IntegrationProbe";
}

internal static class ProbeBehaviours
{
    public const string Succeed = "succeed";

    /// <summary>Returns a failure result: a deterministic failure.</summary>
    public const string Fail = "fail";

    /// <summary>Throws an exception whose message looks like a connection string.</summary>
    public const string Throw = "throw";

    /// <summary>Throws on the first attempt and succeeds on the next.</summary>
    public const string ThrowOnce = "throw-once";

    /// <summary>Waits on its token for ever.</summary>
    public const string Block = "block";

    /// <summary>Waits on its token for ever on the first attempt, and succeeds on the next.</summary>
    public const string BlockFirst = "block-first";

    /// <summary>Waits on its token for ever on the first attempt, and throws on every later one.</summary>
    public const string BlockFirstThenThrow = "block-first-then-throw";

    /// <summary>
    /// Waits on its token for ever on the first attempt, throws on the second once its node's scheduler has started
    /// shutting down, and succeeds on every later one.
    /// </summary>
    public const string BlockFirstThenThrowWhileStopping = "block-first-then-throw-while-stopping";

    /// <summary>
    /// Waits on its token on the first attempt and returns success once that is cancelled, as a handler that finishes
    /// its work just as its node stops; succeeds on every later one.
    /// </summary>
    public const string FinishFirstAsNodeStops = "finish-first-as-node-stops";

    /// <summary>Returns a retry at <see cref="ProbePayload.Seconds"/> from now on every run.</summary>
    public const string RETRY_IN = "retry-in";

    /// <summary>Defers to <see cref="ProbePayload.Seconds"/> from now on its first run, and succeeds on every later one.</summary>
    public const string DEFER_FIRST = "defer-first";

    /// <summary>Defers to <see cref="ProbePayload.Seconds"/> from now on its first run, and throws on every later one.</summary>
    public const string DEFER_FIRST_THEN_THROW = "defer-first-then-throw";

    public const string FailureMessage = "Form 12 has no schema.";

    public const string SecretMessage = "Host=db;Password=secret";
}

/// <summary>
/// A handler whose invocations a test can observe, with its behaviour chosen per job by the payload.
/// </summary>
internal sealed class ProbeJobHandler(
    ProbeInvocations invocations,
    [FromKeyedServices(QuartzRegistration.SchedulerName)] ISchedulerFactory schedulers,
    ILogger<ProbeJobHandler> logger)
    : BackgroundJobHandler<ProbePayload>(logger)
{
    protected override async Task<JobOutcome> ExecuteAsync(
        BackgroundJobContext job,
        ProbePayload payload,
        CancellationToken cancellationToken)
    {
        invocations.Record(job);
        if (payload.Behaviour == ProbeBehaviours.Fail)
        {
            return new JobOutcome.Failed(ProbeBehaviours.FailureMessage);
        }

        if (OutcomeOf(job, payload) is { } outcome)
        {
            return outcome;
        }

        await PlayAttemptAsync(job, payload.Behaviour, cancellationToken);
        return JobOutcome.Success;
    }

    // Counted by runs rather than by attempt, since a defer gives its attempt back. This run is already recorded.
    private JobOutcome? OutcomeOf(BackgroundJobContext job, ProbePayload payload)
    {
        var later = DateTimeOffset.UtcNow.AddSeconds(payload.Seconds);
        var firstRun = invocations.CountFor(job.JobId) == 1;
        return payload.Behaviour switch
        {
            ProbeBehaviours.RETRY_IN => new JobOutcome.Retry(later),
            ProbeBehaviours.DEFER_FIRST or ProbeBehaviours.DEFER_FIRST_THEN_THROW when firstRun => new JobOutcome.Defer(later),
            ProbeBehaviours.DEFER_FIRST_THEN_THROW => throw new InvalidOperationException(ProbeBehaviours.SecretMessage),
            _ => null,
        };
    }

    // Throws, waits or does nothing, as the behaviour says for this attempt; an attempt that returns succeeds.
    private async Task PlayAttemptAsync(BackgroundJobContext job, string behaviour, CancellationToken cancellationToken)
    {
        switch (behaviour)
        {
            case ProbeBehaviours.Throw:
            case ProbeBehaviours.ThrowOnce when job.AttemptCount == 1:
            case ProbeBehaviours.BlockFirstThenThrow when job.AttemptCount > 1:
                throw new InvalidOperationException(ProbeBehaviours.SecretMessage);
            case ProbeBehaviours.BlockFirstThenThrowWhileStopping when job.AttemptCount == 2:
                await WaitForSchedulerToStopAsync(cancellationToken);
                throw new InvalidOperationException(ProbeBehaviours.SecretMessage);
            case ProbeBehaviours.FinishFirstAsNodeStops when job.AttemptCount == 1:
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return;
            case ProbeBehaviours.Block:
            case ProbeBehaviours.BlockFirst when job.AttemptCount == 1:
            case ProbeBehaviours.BlockFirstThenThrow when job.AttemptCount == 1:
            case ProbeBehaviours.BlockFirstThenThrowWhileStopping when job.AttemptCount == 1:
                await BlockAsync(job, cancellationToken);
                return;
        }
    }

    // Puts the throw in the window where a stopping scheduler refuses new triggers but still completes the firings it
    // waits for.
    private async Task WaitForSchedulerToStopAsync(CancellationToken cancellationToken)
    {
        var scheduler = await schedulers.GetScheduler(cancellationToken);
        while (scheduler.Status is not (SchedulerStatus.ShuttingDown or SchedulerStatus.Shutdown))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }
    }

    private async Task BlockAsync(BackgroundJobContext job, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            invocations.RecordCancellation(job.JobId);
            throw;
        }
    }
}

/// <summary>What a <see cref="ProbeJobHandler"/> saw, per test.</summary>
internal sealed class ProbeInvocations
{
    private readonly ConcurrentQueue<ProbeRun> _runs = new();
    private readonly ConcurrentDictionary<long, DateTime> _cancellations = new();

    public IReadOnlyCollection<ProbeRun> Runs => _runs;

    public void Record(BackgroundJobContext job) =>
        _runs.Enqueue(new ProbeRun(job, Activity.Current?.TraceId.ToString(), Activity.Current?.Source.Name, DateTime.UtcNow));

    public void RecordCancellation(long jobId) => _cancellations.TryAdd(jobId, DateTime.UtcNow);

    public DateTime? CancelledAt(long jobId) => _cancellations.TryGetValue(jobId, out var at) ? at : null;

    public int CountFor(long jobId) => _runs.Count(run => run.Job.JobId == jobId);
}

internal sealed record ProbeRun(BackgroundJobContext Job, string? TraceId, string? ActivitySource, DateTime StartedAt);

/// <summary>The dead-letter handler of the probe job type: records every job it is called for.</summary>
internal sealed class ProbeDeadLetterHandler(ProbeDeadLetters deadLetters) : IJobDeadLetterHandler
{
    public string JobType => ProbePayload.JobType;

    public Task OnDeadLetteredAsync(BackgroundJobContext job, CancellationToken cancellationToken)
    {
        deadLetters.Record(job);
        return Task.CompletedTask;
    }
}

/// <summary>What a <see cref="ProbeDeadLetterHandler"/> was called for, per node.</summary>
internal sealed class ProbeDeadLetters
{
    private readonly ConcurrentQueue<BackgroundJobContext> _jobs = new();

    public void Record(BackgroundJobContext job) => _jobs.Enqueue(job);

    public IReadOnlyList<BackgroundJobContext> For(long jobId) => [.. _jobs.Where(job => job.JobId == jobId)];
}
