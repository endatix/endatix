using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Infrastructure.Identity.SigningKeys;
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

internal sealed record FollowUpPublication(long FormId, long Id) : IBackgroundJobPayload
{
    // Persisted on the job row and in the scheduler's keys: never change it.
    public static string JobType => "FormPublicationFollowUp";
}

internal sealed class CheckPublicationJob(PublicationRun run, ILogger<CheckPublicationJob> log)
    : BackgroundJobHandler<CheckPublication>(log)
{
    protected override Task<JobOutcome> ExecuteAsync(BackgroundJobContext job, CheckPublication payload, CancellationToken cancellationToken) =>
        PublicationJobOutcome.Of(run.CheckAsync(new(job.TenantId, payload.FormId, payload.Id), cancellationToken));
}

internal sealed class CommitPublicationJob(PublicationRun run, ILogger<CommitPublicationJob> log)
    : BackgroundJobHandler<CommitPublication>(log)
{
    protected override Task<JobOutcome> ExecuteAsync(BackgroundJobContext job, CommitPublication payload, CancellationToken cancellationToken) =>
        PublicationJobOutcome.Of(run.CommitLiveAsync(new(job.TenantId, payload.FormId, payload.Id), cancellationToken));
}

// The published stage has a job of its own, so a commit job that ends after the live write (cancelled, dead-lettered)
// is never read as a failure of the follow-up work.
internal sealed class FollowUpPublicationJob(PublicationRun run, ILogger<FollowUpPublicationJob> log)
    : BackgroundJobHandler<FollowUpPublication>(log)
{
    protected override Task<JobOutcome> ExecuteAsync(BackgroundJobContext job, FollowUpPublication payload, CancellationToken cancellationToken) =>
        PublicationJobOutcome.Of(run.CompleteAsync(new(job.TenantId, payload.FormId, payload.Id), cancellationToken));
}

/// <summary>How one publication delivery ends for Jobs, the same for each stage (check, commit, follow-up). The
/// publication row, not the job, holds the outcome, so no stage returns <see cref="JobOutcome.Failed"/>: a refusal or a
/// failure the delivery recorded on the row completes its job. A delivery that could not settle its claim or confirm a
/// failure retries once the longest claim has passed, a time of its own so that no configured retry delay can bring it
/// back while a healthy attempt still holds the claim. Jobs dead-letters it once the attempts are spent, and the sweep
/// then fails that stage. Any other exception retries after the job type's backoff, as a throw does.</summary>
internal static class PublicationJobOutcome
{
    internal static async Task<JobOutcome> Of(Task delivery, TimeProvider? clock = null)
    {
        try
        {
            await delivery;
            return JobOutcome.Success;
        }
        catch (PublicationRetryException)
        {
            var now = (clock ?? TimeProvider.System).GetUtcNow();
            return new JobOutcome.Retry(now.AddSeconds(PublicationProgress.RETRY_BACKOFF_SECONDS));
        }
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
        // The sweep runs publication checks on every host, and they sign review tokens: a host without the key fails at start.
        services.RequireSubmissionSigningKey();
        services.AddQueuedOrInline<IPublicationDispatch>(
            (provider, queue) => ActivatorUtilities.CreateInstance<QueuedPublicationDispatch>(provider, queue),
            provider => ActivatorUtilities.CreateInstance<InlinePublicationDispatch>(provider));
        services.AddScoped<PublicationSweep>();
        services.AddHostedService<PublicationSweepService>();
        services.AddBackgroundJobHandler<CheckPublicationJob, CheckPublication>(JobDefaults);
        services.AddBackgroundJobHandler<CommitPublicationJob, CommitPublication>(JobDefaults);
        return services.AddBackgroundJobHandler<FollowUpPublicationJob, FollowUpPublication>(JobDefaults);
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
