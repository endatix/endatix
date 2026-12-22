using System.Diagnostics;
using Endatix.Core.Abstractions.BackgroundJobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>
/// Calls the <see cref="IJobDeadLetterHandler"/>s of a job type once a job of that type is dead-lettered, with the
/// job's row as it reads then. Called after the write that dead-lettered the row landed: the row stays as it is
/// whatever the handlers do.
/// </summary>
/// <remarks>
/// At most once. Nothing records that the call was made, so a node lost between the write and the call loses it.
/// </remarks>
internal sealed class JobDeadLetterNotifier(
    IServiceProvider services,
    JobsShutdownSignal shutdownSignal,
    ILogger<JobDeadLetterNotifier> logger)
{
    /// <summary>Calls the handlers of the job's type for the job row.</summary>
    public async Task NotifyAsync(ReclaimableJob job)
    {
        var handlers = services.GetKeyedServices<Func<IServiceProvider, IJobDeadLetterHandler>>(job.JobType).ToList();
        if (handlers.Count == 0 || await ReadJobAsync(job) is not { } read)
        {
            return;
        }

        using var activity = BackgroundJobsTelemetry.StartDeadLetter(read);
        await CallAsync(handlers, CallFor(read, activity));
    }

    // Each handler gets the job type's runtime ceiling, on the scheduler's clock as an attempt does.
    private DeadLetterCall CallFor(ClaimedJob read, Activity? activity) =>
        new(
            services.GetRequiredService<IJobExecutionContextResolver>().Resolve(read),
            services.GetRequiredService<JobTypePolicies>().For(read.JobType).MaxRuntime,
            services.GetRequiredKeyedService<TimeProvider>(QuartzRegistration.SchedulerName),
            activity);

    // Not cancelled by the host stopping: the dead-letter write is not either, so it can land after the signal.
    private Task<ClaimedJob?> ReadJobAsync(ReclaimableJob job) =>
        services.GetRequiredService<IBackgroundJobStateRepository>().ReadJobAsync(job, CancellationToken.None);

    // One handler's failure, to be built included, does not keep the others from being called, and none shares the
    // scoped services another left behind.
    private async Task CallAsync(List<Func<IServiceProvider, IJobDeadLetterHandler>> handlers, DeadLetterCall call)
    {
        foreach (var build in handlers)
        {
            await CallOneAsync(build, call);
        }
    }

    // A handler that hangs is cancelled at the runtime ceiling, which frees the worker, and the handlers after it still run.
    private async Task CallOneAsync(Func<IServiceProvider, IJobDeadLetterHandler> build, DeadLetterCall call)
    {
        using var runtime = new CancellationTokenSource(call.MaxRuntime, call.Clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdownSignal.Token, runtime.Token);
        try
        {
            await using var scope = services.CreateAsyncScope();
            await build(scope.ServiceProvider).OnDeadLetteredAsync(call.Context, linked.Token);
        }
        catch (OperationCanceledException stopped) when (shutdownSignal.IsRaised)
        {
            logger.LogWarning(stopped, HANDLER_STOPPED, call.Context.JobId, call.Context.JobType);
        }
        catch (Exception exception) // Any failure: the dead-letter has landed, and no handler may reach the job runtime.
        {
            // The exception's text can carry secrets, so the span names its type only; the logger keeps the exception.
            call.Activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            logger.LogError(exception, HANDLER_FAILED, call.Context.JobId, call.Context.JobType);
        }
    }

    private const string HANDLER_STOPPED =
        "The dead-letter handler of background job {JobId} ({JobType}) was stopped by the host stopping; the job stays dead-lettered";

    private const string HANDLER_FAILED =
        "The dead-letter handler of background job {JobId} ({JobType}) failed or ran past the job type's runtime ceiling; the job stays dead-lettered";

    private sealed record DeadLetterCall(BackgroundJobContext Context, TimeSpan MaxRuntime, TimeProvider Clock, Activity? Activity);
}

/// <summary>Calls a dead-lettered job's handlers, from a scope of its own.</summary>
internal static class JobDeadLetterScope
{
    /// <summary>
    /// Calls the dead-letter handlers of <paramref name="job"/>'s type for its row, in a new scope, after the write that
    /// dead-lettered it landed. Never throws: the dead-letter has landed whatever the handlers, building them, reading
    /// the row or disposing their scope do.
    /// </summary>
    public static async Task NotifyDeadLetteredAsync(this IServiceScopeFactory scopeFactory, ReclaimableJob job, ILogger logger)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<JobDeadLetterNotifier>().NotifyAsync(job);
        }
        catch (Exception exception) // Any failure: the dead-letter has landed, and nothing here may reach the job runtime.
        {
            logger.LogError(
                exception,
                "Calling the dead-letter handlers of background job {JobId} ({JobType}) failed; the job stays dead-lettered",
                job.JobId,
                job.JobType);
        }
    }
}
