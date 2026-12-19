using Endatix.Core.Abstractions.BackgroundJobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>
/// Calls the <see cref="IJobDeadLetterHandler"/>s of a job type once a job of that type is dead-lettered, with the
/// job's row as it reads then. Called after the write that dead-lettered the row landed, and never throws: the row
/// stays as it is.
/// </summary>
/// <remarks>
/// At most once. Nothing records that the call was made, so a node lost between the write and the call loses it.
/// </remarks>
internal sealed class JobDeadLetterNotifier(
    IServiceProvider services,
    JobsShutdownSignal shutdownSignal,
    ILogger<JobDeadLetterNotifier> logger)
{
    /// <summary>Calls the handlers of <paramref name="jobType"/> for the job row <paramref name="jobId"/>.</summary>
    public async Task NotifyAsync(long jobId, string jobType)
    {
        try
        {
            var handlers = HandlersFor(jobType);
            if (handlers.Count > 0 && await ReadContextAsync(new ReclaimableJob(jobId, jobType)) is { } context)
            {
                await CallAsync(handlers, context);
            }
        }
        catch (Exception exception) // Any failure: the job is dead-lettered whatever its handlers do.
        {
            LogFailed(jobId, jobType, exception);
        }
    }

    private List<IJobDeadLetterHandler> HandlersFor(string jobType) =>
        [.. services.GetServices<IJobDeadLetterHandler>()
            .Where(handler => string.Equals(handler.JobType, jobType, StringComparison.Ordinal))];

    private async Task<BackgroundJobContext?> ReadContextAsync(ReclaimableJob job) =>
        await services.GetRequiredService<IBackgroundJobStateRepository>().ReadJobAsync(job, shutdownSignal.Token)
            is { } read
            ? services.GetRequiredService<IJobExecutionContextResolver>().Resolve(read)
            : null;

    // One handler's failure does not keep the others from being called.
    private async Task CallAsync(List<IJobDeadLetterHandler> handlers, BackgroundJobContext context)
    {
        foreach (var handler in handlers)
        {
            try
            {
                await handler.OnDeadLetteredAsync(context, shutdownSignal.Token);
            }
            catch (Exception exception) // Any failure of one handler.
            {
                LogFailed(context.JobId, context.JobType, exception);
            }
        }
    }

    // The exception's text can carry secrets; the logger keeps the exception for the operator.
    private void LogFailed(long jobId, string jobType, Exception exception) =>
        logger.LogError(
            exception,
            "The dead-letter handler of background job {JobId} ({JobType}) failed; the job stays dead-lettered",
            jobId,
            jobType);
}

/// <summary>Calls a dead-lettered job's handlers in a scope of their own.</summary>
internal static class JobDeadLetterScope
{
    /// <summary>
    /// Calls the dead-letter handlers of <paramref name="jobType"/> for the job row <paramref name="jobId"/>, in a new
    /// scope, after the write that dead-lettered it landed. Never throws: the dead-letter has landed whatever the
    /// handlers, or their scope, do.
    /// </summary>
    public static async Task NotifyDeadLetteredAsync(
        this IServiceScopeFactory scopeFactory,
        long jobId,
        string jobType,
        ILogger logger)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<JobDeadLetterNotifier>().NotifyAsync(jobId, jobType);
        }
        catch (Exception exception) // Any failure, a handler's scope that fails to dispose included.
        {
            logger.LogError(exception, "Calling the dead-letter handlers of background job {JobId} failed", jobId);
        }
    }
}
