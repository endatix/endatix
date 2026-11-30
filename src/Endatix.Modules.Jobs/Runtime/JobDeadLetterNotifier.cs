using Endatix.Core.Abstractions.BackgroundJobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>
/// Calls the <see cref="IJobDeadLetterHandler"/>s of a job type once a job of that type is dead-lettered, in a scope of
/// their own. Called after the write that dead-lettered the row landed, and never throws: the row stays as it is.
/// </summary>
/// <remarks>
/// At most once. Nothing records that the call was made, so a node lost between the write and the call loses it.
/// </remarks>
internal sealed class JobDeadLetterNotifier(
    IServiceScopeFactory scopeFactory,
    JobsShutdownSignal shutdownSignal,
    ILogger<JobDeadLetterNotifier> logger)
{
    /// <summary>Calls the handlers for <paramref name="job"/>, as its last attempt claimed it.</summary>
    public async Task NotifyAsync(ClaimedJob job)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await NotifyInScopeAsync(scope.ServiceProvider, job);
        }
        catch (Exception exception) // Any failure: the job is dead-lettered whatever its handlers do.
        {
            LogFailed(job.Id, job.JobType, exception);
        }
    }

    /// <summary>Calls the handlers for the job row <paramref name="jobId"/>, read as it is now.</summary>
    public async Task NotifyAsync(long jobId, string jobType)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            if (!HandlersFor(services, jobType).Any())
            {
                return;
            }

            var job = await services.GetRequiredService<IBackgroundJobStateRepository>()
                .ReadJobAsync(jobId, shutdownSignal.Token);
            if (job is not null)
            {
                await NotifyInScopeAsync(services, job);
            }
        }
        catch (Exception exception) // Any failure: the job is dead-lettered whatever its handlers do.
        {
            LogFailed(jobId, jobType, exception);
        }
    }

    private async Task NotifyInScopeAsync(IServiceProvider services, ClaimedJob job)
    {
        var handlers = HandlersFor(services, job.JobType).ToList();
        if (handlers.Count == 0)
        {
            return;
        }

        var context = services.GetRequiredService<IJobExecutionContextResolver>().Resolve(job);
        foreach (var handler in handlers)
        {
            try
            {
                await handler.OnDeadLetteredAsync(context, shutdownSignal.Token);
            }
            catch (Exception exception) // One handler's failure does not keep the others from being called.
            {
                LogFailed(job.Id, job.JobType, exception);
            }
        }
    }

    private static IEnumerable<IJobDeadLetterHandler> HandlersFor(IServiceProvider services, string jobType) =>
        services.GetServices<IJobDeadLetterHandler>()
            .Where(handler => string.Equals(handler.JobType, jobType, StringComparison.Ordinal));

    // The exception's type only in the message: its text can carry secrets, and the logger keeps the exception.
    private void LogFailed(long jobId, string jobType, Exception exception) =>
        logger.LogError(
            exception,
            "The dead-letter handler of background job {JobId} ({JobType}) failed; the job stays dead-lettered",
            jobId,
            jobType);
}
