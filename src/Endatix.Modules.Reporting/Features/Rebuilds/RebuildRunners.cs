using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Modules.Reporting.Features.Rebuilds;

/// <summary>
/// Starts a run of a rebuild once its record has committed: as a background job where the host has the job queue,
/// inline in the request where it has none. Callers never branch on which.
/// </summary>
internal interface IRebuildRunner
{
    /// <summary>Starts the run. Safe to call again for the same run: a queued run is enqueued once.</summary>
    Task StartAsync(RebuildRef target, CancellationToken cancellationToken);

    /// <summary>
    /// A rebuild commits before its job is enqueued, so a crash between the two leaves it unfinished with no job.
    /// Enqueues such a rebuild again, which the job's dedup key makes harmless; any other rebuild is left as it is.
    /// </summary>
    Task HealAsync(ReportingRebuild rebuild, CancellationToken cancellationToken);

    /// <summary>
    /// Leaves no rebuild stranded when the request that saved it fails before its run started: a queued host leaves it
    /// for the heal to enqueue, a host that runs in the request stops it, resumable.
    /// </summary>
    Task AbandonAsync(RebuildRef target);

    /// <summary>Whether runs wait in a job queue; without one a queued rebuild is only ever one a request left behind.</summary>
    bool Queues { get; }
}

/// <summary>Enqueues each run as a background job and records the job on the rebuild.</summary>
internal sealed class QueuedRebuildRunner(IBackgroundJobQueue queue, IReportingDbContext db) : IRebuildRunner
{
    public bool Queues => true;

    // The next read of current, or the next start, enqueues it (HealAsync); the dedup key makes that safe.
    public Task AbandonAsync(RebuildRef target) => Task.CompletedTask;

    // Only a queued rebuild can be missing its job: a running one has a job running it, even when its JobId was lost
    // to the job moving it first. The rebuild was read through this scope's context, so RecordJob updates it.
    public Task HealAsync(ReportingRebuild rebuild, CancellationToken cancellationToken) =>
        rebuild is { Status: ReportingRebuildStatus.Queued, JobId: null }
            ? StartAsync(RebuildQueries.RefOf(rebuild), cancellationToken)
            : Task.CompletedTask;

    public async Task StartAsync(RebuildRef target, CancellationToken cancellationToken)
    {
        var rebuild = await db.ReportingRebuilds.SingleOrDefaultAsync(
            item => item.Id == target.RebuildId && item.TenantId == target.TenantId,
            cancellationToken);
        if (rebuild is null)
        {
            return;
        }

        // The key names one run, so enqueueing it again returns the same job; a resume is a new run with a key of its own.
        var jobId = await queue.EnqueueAsync(
            BackgroundJobRequest.Create(
                new RebuildPayload(target.FormId, target.RebuildId, target.Run),
                target.TenantId,
                rebuild.StartedById,
                dedupKey: $"{target.RebuildId}:run:{target.Run}"),
            cancellationToken);
        await RecordJobAsync(rebuild, jobId, cancellationToken);
    }

    /// <summary>
    /// Links the rebuild to its job for operators and for the heal. When the job moved the rebuild first, it was
    /// enqueued all the same; only that link is lost.
    /// </summary>
    private async Task RecordJobAsync(ReportingRebuild rebuild, long jobId, CancellationToken cancellationToken)
    {
        rebuild.RecordJob(jobId);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            ((DbContext)db).Entry(rebuild).State = EntityState.Detached;
        }
    }
}

/// <summary>Runs each run in the request, for hosts without the job queue.</summary>
internal sealed class InlineRebuildRunner(RebuildRun run) : IRebuildRunner
{
    public bool Queues => false;

    /// <summary>Nothing will run it once its request failed, so it stops, on a token the failed request does not cancel.</summary>
    public Task AbandonAsync(RebuildRef target) => run.StopIfRunningAsync(target, CancellationToken.None);

    /// <summary>A run in a request has no job to lose.</summary>
    public Task HealAsync(ReportingRebuild rebuild, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// A run the request leaves (a closed page, a proxy timeout, an error) has no job to continue it, so it stops, on a
    /// token the aborted request does not cancel. A stopped rebuild resumes from its cursor.
    /// </summary>
    public async Task StartAsync(RebuildRef target, CancellationToken cancellationToken)
    {
        try
        {
            await run.RunAsync(target, attempt: null, cancellationToken);
        }
        finally
        {
            await run.StopIfRunningAsync(target, CancellationToken.None);
        }
    }
}

/// <summary>Runs, or continues, one run of a rebuild.</summary>
internal sealed record RebuildPayload(long FormId, long RebuildId, int Run) : IBackgroundJobPayload
{
    // Persisted on the job row and in the scheduler's keys: never change it.
    public static string JobType => "ReportingRebuild";
}

internal sealed class RebuildJobHandler(RebuildRun run, Microsoft.Extensions.Logging.ILogger<RebuildJobHandler> logger)
    : BackgroundJobHandler<RebuildPayload>(logger)
{
    protected override async Task<JobOutcome> ExecuteAsync(
        BackgroundJobContext job,
        RebuildPayload payload,
        CancellationToken cancellationToken) =>
        JobOutcome.FromResult(await run.RunAsync(
            new RebuildRef(job.TenantId, payload.FormId, payload.RebuildId, payload.Run),
            $"job {job.JobId} attempt {job.AttemptCount}",
            cancellationToken));
}

internal static class RebuildRegistration
{
    /// <summary>The job, the runner the host supports, and the sweep that ends stalled rebuilds.</summary>
    public static IServiceCollection AddReportingRebuilds(this IServiceCollection services)
    {
        services.AddSingleton<RebuildRun>();
        services.AddScoped<RebuildSweep>();
        services.AddHostedService<RebuildSweepService>();
        services.AddQueuedOrInline<IRebuildRunner>(
            (provider, queue) => new QueuedRebuildRunner(queue, provider.GetRequiredService<IReportingDbContext>()),
            provider => new InlineRebuildRunner(provider.GetRequiredService<RebuildRun>()));
        // A run continues from its cursor, so retries are cheap and come soon. One attempt covers far more than the
        // forms we serve (about 6 ms a submission on PostgreSQL, 16 ms on SQL Server); past its runtime it is retried.
        return services.AddBackgroundJobHandler<RebuildJobHandler, RebuildPayload>(
            new BackgroundJobTypeDefaults
            {
                MaxAttempts = 8,
                MaxConcurrency = 2,
                BackoffBaseSeconds = 5,
                BackoffCapSeconds = 300,
                MaxRuntimeMinutes = 60,
            });
    }
}
