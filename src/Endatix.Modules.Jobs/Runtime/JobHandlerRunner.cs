using System.Diagnostics;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Infrastructure.Result;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>
/// Runs a claimed attempt's handler under every limit that can stop it — the scheduler's token, host shutdown,
/// the runtime ceiling, counted on the scheduler's clock, and the row's own cancellation — and says how the run ended.
/// </summary>
internal sealed class JobHandlerRunner(
    IServiceScopeFactory scopeFactory,
    JobHandlerRegistry registry,
    IOptions<BackgroundJobsOptions> options,
    JobsShutdownSignal shutdownSignal,
    [FromKeyedServices(QuartzRegistration.SchedulerName)] TimeProvider clock,
    ILogger<JobHandlerRunner> logger)
{
    public async Task<HandlerRun> RunAsync(ClaimedAttempt attempt, CancellationToken schedulerToken)
    {
        using var runtime = new CancellationTokenSource(attempt.Policy.MaxRuntime, clock);
        await using var watcher = CancellationWatcher.Start(scopeFactory, WatchedAttemptOf(attempt), logger);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            schedulerToken, shutdownSignal.Token, runtime.Token, watcher.Token);

        var invocation = await InvokeAsync(attempt.Job, linked.Token);
        var end = DecideEnd(SignalsOf(watcher, invocation, schedulerToken));
        return new HandlerRun(end, invocation.Outcome, invocation.Thrown, runtime.IsCancellationRequested);
    }

    // A handler that returned success did its work whenever the shutdown came, so it is recorded: leaving it for
    // recovery would run that work a second time.
    private HandlerRunSignals SignalsOf(CancellationWatcher watcher, HandlerInvocation invocation, CancellationToken schedulerToken) =>
        new(
            RowCanceled: watcher.SawCancellation,
            RowSuperseded: watcher.SawSupersession,
            Succeeded: invocation.Outcome is JobOutcome.Succeeded,
            ShuttingDown: shutdownSignal.IsRaised || schedulerToken.IsCancellationRequested,
            Threw: invocation.Thrown is not null,
            Returned: invocation.Outcome);

    /// <summary>
    /// Checked in this order: a cancelled or superseded row wins over whatever the handler did, and success wins
    /// over a shutdown that arrived after the work was done. Any other outcome a handler returned during a shutdown is
    /// left for recovery, as a throw is: the handler may have returned it only because it was cancelled.
    /// </summary>
    internal static AttemptEnd DecideEnd(HandlerRunSignals signals) => signals switch
    {
        { RowCanceled: true } => AttemptEnd.Canceled,
        { RowSuperseded: true } => AttemptEnd.Superseded,
        { Succeeded: true } => AttemptEnd.Succeeded,
        { ShuttingDown: true } => AttemptEnd.HostShutdown,
        { Threw: true } => AttemptEnd.Threw,
        { Returned: JobOutcome.Retry } => AttemptEnd.RetryRequested,
        { Returned: JobOutcome.Defer } => AttemptEnd.Deferred,
        _ => AttemptEnd.ReturnedFailure,
    };

    private WatchedAttempt WatchedAttemptOf(ClaimedAttempt attempt) =>
        new(attempt.Ref, TimeSpan.FromSeconds(options.Value.CancellationPollSeconds));

    private async Task<HandlerInvocation> InvokeAsync(ClaimedJob job, CancellationToken cancellationToken)
    {
        using var activity = BackgroundJobsTelemetry.StartExecution(job);
        try
        {
            return new HandlerInvocation(await ExecuteHandlerAsync(job, activity, cancellationToken), null);
        }
        catch (JobScopeMismatchException mismatch)
        {
            return WrongScope(job, activity, mismatch);
        }
        catch (Exception exception)
        {
            // The type name only, because a message can carry secrets, which is why none reaches the row either.
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            return new HandlerInvocation(null, exception);
        }
    }

    // Deterministic: no retry changes a job's scope, so it is a returned failure, not a transient throw.
    private HandlerInvocation WrongScope(ClaimedJob job, Activity? activity, JobScopeMismatchException mismatch)
    {
        activity?.SetStatus(ActivityStatusCode.Error, nameof(JobScopeMismatchException));
        logger.LogWarning(mismatch, "Background job {JobId} ({JobType}) ran in the wrong scope", job.Id, job.JobType);
        return new HandlerInvocation(new JobOutcome.Failed(JobScopeMismatchException.WrongScope), null);
    }

    private async Task<JobOutcome> ExecuteHandlerAsync(
        ClaimedJob job,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var jobContext = scope.ServiceProvider.GetRequiredService<IJobExecutionContextResolver>().Resolve(job);
        var handler = registry.Resolve(scope.ServiceProvider, job.JobType)
            ?? throw new InvalidOperationException(
                $"No background job handler is registered for job type '{job.JobType}'.");

        // A handler that returns null broke its contract; it is treated as a throw, so the job retries.
        var outcome = await handler.ExecuteAsync(jobContext, cancellationToken)
            ?? throw new InvalidOperationException(
                $"The background job handler for job type '{job.JobType}' returned no outcome.");
        MarkFailed(activity, outcome);
        return outcome;
    }

    // No description: the reason the handler gave goes on the row.
    private static void MarkFailed(Activity? activity, JobOutcome outcome)
    {
        if (outcome is JobOutcome.Failed or JobOutcome.Retry)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
        }
    }

    private sealed record HandlerInvocation(JobOutcome? Outcome, Exception? Thrown);
}

/// <summary>How the handler's run ended, and what it returned or threw.</summary>
internal sealed record HandlerRun(AttemptEnd End, JobOutcome? Outcome, Exception? Thrown, bool RuntimeReached);

/// <summary>What the wrapper saw when a handler's run ended.</summary>
/// <param name="RowCanceled">The row was seen <c>Canceled</c> while the handler ran.</param>
/// <param name="RowSuperseded">The row was seen to belong to another attempt, or to be gone.</param>
/// <param name="Succeeded">The handler returned success.</param>
/// <param name="ShuttingDown">The host or the scheduler was stopping when the handler ended.</param>
/// <param name="Threw">The handler threw rather than returned.</param>
/// <param name="Returned">The outcome the handler returned, when it returned one.</param>
internal readonly record struct HandlerRunSignals(
    bool RowCanceled,
    bool RowSuperseded,
    bool Succeeded,
    bool ShuttingDown,
    bool Threw,
    JobOutcome? Returned = null);
