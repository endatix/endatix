using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.FormPublications;

internal sealed record CheckPublication(long FormId, long Id) : IBackgroundJobPayload
{
    public static string JobType => "FormPublicationCheck";
}

internal sealed record CommitPublication(long FormId, long Id) : IBackgroundJobPayload
{
    public static string JobType => "FormPublicationCommit";
}

internal sealed class CheckPublicationJob(PublicationRun run, PublicationAvailability availability, ILogger<CheckPublicationJob> log)
    : BackgroundJobHandler<CheckPublication>(log)
{
    protected override async Task<Result> ExecuteAsync(BackgroundJobContext job, CheckPublication payload, CancellationToken cancellationToken)
    {
        var key = new PublicationKey(job.TenantId, payload.FormId, payload.Id);
        if (!availability.Enabled)
        {
            await run.StopDisabledJobAsync(key, PublicationPhase.BeforeCommit, cancellationToken);
            return Result.Error("Publication is disabled on this host.");
        }
        await run.CheckAsync(key, cancellationToken);
        return await run.WasStoppedAsync(key, cancellationToken)
            ? Result.Error("Publication was stopped on a disabled host.") : Result.Success();
    }
}

internal sealed class CommitPublicationJob(PublicationRun run, PublicationAvailability availability, ILogger<CommitPublicationJob> log)
    : BackgroundJobHandler<CommitPublication>(log)
{
    protected override async Task<Result> ExecuteAsync(BackgroundJobContext job, CommitPublication payload, CancellationToken cancellationToken)
    {
        var key = new PublicationKey(job.TenantId, payload.FormId, payload.Id);
        if (!availability.Enabled)
        {
            await run.StopDisabledJobAsync(key, PublicationPhase.AfterCommit, cancellationToken);
            return Result.Error("Publication is disabled on this host.");
        }
        await run.CommitAsync(key, cancellationToken);
        return await run.WasStoppedAsync(key, cancellationToken)
            ? Result.Error("Publication was stopped on a disabled host.") : Result.Success();
    }
}

internal static class PublicationRegistration
{
    internal static void AddFormPublications(this IServiceCollection services)
    {
        services.AddScoped<IFormPublicationStage, DefinitionChecksStage>();
        services.AddScoped<PublicationStages>();
        services.AddScoped<PublicationLock>();
        services.AddScoped<PublicationRequests>();
        services.AddScoped<PublicationRun>();
        services.AddScoped<PublicationCommit>();
        services.AddScoped<PublicationLiveCommit>();
        services.AddStageRecovery();
        services.AddScoped<LegacyPublicationWrite>();
        services.AddScoped<LegacyPublicationResult>();
        services.AddScoped<IPublicationDispatch>(provider => provider.GetService<IBackgroundJobQueue>() is { } queue
            ? ActivatorUtilities.CreateInstance<QueuedPublicationDispatch>(provider, queue)
            : ActivatorUtilities.CreateInstance<InlinePublicationDispatch>(provider));
        services.AddHostedService<PublicationWorker>();
        services.AddBackgroundJobHandler<CheckPublicationJob, CheckPublication>(new() { MaxAttempts = 3 });
        services.AddBackgroundJobHandler<CommitPublicationJob, CommitPublication>(new() { MaxAttempts = 3 });
    }

    private static void AddStageRecovery(this IServiceCollection services)
    {
        services.AddScoped<PublicationAttempt>();
        services.AddScoped<PublicationFailures>();
        services.AddScoped<PublicationStageDelivery>();
        services.AddScoped<PublicationStageWork>();
    }
}
