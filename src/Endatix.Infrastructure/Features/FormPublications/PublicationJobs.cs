using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed record CheckPublication(long FormId, long Id) : IBackgroundJobPayload
{
    // Persisted on the job row and in the scheduler's keys: never change it.
    public static string JobType => "FormPublicationCheck";
}

internal sealed record CommitPublication(long FormId, long Id) : IBackgroundJobPayload
{
    // Persisted on the job row and in the scheduler's keys: never change it.
    public static string JobType => "FormPublicationCommit";
}

internal sealed class CheckPublicationJob(PublicationRun run, ILogger<CheckPublicationJob> log)
    : BackgroundJobHandler<CheckPublication>(log)
{
    protected override async Task<Result> ExecuteAsync(BackgroundJobContext job, CheckPublication payload, CancellationToken cancellationToken)
    {
        await run.CheckAsync(new(job.TenantId, payload.FormId, payload.Id), cancellationToken);
        return Result.Success();
    }
}

internal sealed class CommitPublicationJob(PublicationRun run, ILogger<CommitPublicationJob> log)
    : BackgroundJobHandler<CommitPublication>(log)
{
    protected override async Task<Result> ExecuteAsync(BackgroundJobContext job, CommitPublication payload, CancellationToken cancellationToken)
    {
        await run.CommitAsync(new(job.TenantId, payload.FormId, payload.Id), cancellationToken);
        return Result.Success();
    }
}

internal static class PublicationRegistration
{
    /// <summary>Three attempts, each retry waiting at least the longest stage claim.</summary>
    internal static BackgroundJobTypeDefaults JobDefaults =>
        new() { MaxAttempts = 3, BackoffBaseSeconds = PublicationProgress.RETRY_BACKOFF_SECONDS };

    /// <summary>Admission and status, the stages, the jobs or inline runner the host supports, and the sweep that
    /// dispatches unfinished publications.</summary>
    internal static IServiceCollection AddFormPublications(this IServiceCollection services)
    {
        services.AddPublicationStages();
        services.AddQueuedOrInline<IPublicationDispatch>(
            (provider, queue) => ActivatorUtilities.CreateInstance<QueuedPublicationDispatch>(provider, queue),
            provider => ActivatorUtilities.CreateInstance<InlinePublicationDispatch>(provider));
        services.AddScoped<PublicationSweep>();
        services.AddHostedService<PublicationSweepService>();
        services.AddBackgroundJobHandler<CheckPublicationJob, CheckPublication>(JobDefaults);
        return services.AddBackgroundJobHandler<CommitPublicationJob, CommitPublication>(JobDefaults);
    }

    private static void AddPublicationStages(this IServiceCollection services)
    {
        services.AddScoped<IFormPublicationStage, DefinitionChecksStage>();
        services.AddScoped<PublicationStages>();
        services.AddScoped<PublicationLock>();
        services.AddScoped<PublicationRequests>();
        services.AddScoped<PublicationRun>();
        services.AddScoped<PublicationCommit>();
        services.AddScoped<PublicationLiveCommit>();
        services.AddScoped<PublicationAttempt>();
        services.AddScoped<PublicationFailures>();
        services.AddScoped<PublicationStageDelivery>();
        services.AddScoped<PublicationStageWork>();
    }
}
