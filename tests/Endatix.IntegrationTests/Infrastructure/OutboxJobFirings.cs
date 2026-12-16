using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Modules.Jobs.Persistence;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Quartz;
using Quartz.Extensibility;
using Quartz.Impl;

namespace Endatix.IntegrationTests;

/// <summary>
/// Fires the stored triggers of the outbox subscribers' jobs in the caller's call, through the job wrapper the
/// scheduler fires, so a test sees each subscriber's work done, retried or given up when the call returns.
/// </summary>
/// <remarks>
/// A trigger fires at once, whatever its fire time, so a retry does not wait out its backoff. As the scheduler does,
/// the trigger is then deleted, unless the firing replaced it with the job's next one.
/// </remarks>
internal sealed class OutboxJobFirings(IServiceProvider services)
{
    private readonly Lazy<IReadOnlySet<string>> _jobTypes = new(() =>
    {
        // A host without the Jobs module runs no job.
        if (services.GetService<JobHandlerRegistry>() is not { } handlers)
        {
            return new HashSet<string>();
        }

        return services.GetServices<OutboxJobSubscription>()
            .Select(subscription => subscription.JobType)
            .Where(handlers.Contains)
            .ToHashSet(StringComparer.Ordinal);
    });

    /// <summary>
    /// The job types the outbox's subscriptions enqueue that this host has a handler for. As on a scheduler, whose
    /// execution limits keep it from a job type it cannot run, the jobs of any other type stay queued.
    /// </summary>
    public IReadOnlySet<string> JobTypes => _jobTypes.Value;

    /// <summary>
    /// Fires every stored trigger of a job of <see cref="JobTypes"/> once, oldest job first, as the relay enqueued them;
    /// returns the ids of the jobs fired. A recovery trigger is left to the scheduler, which marks its firing recovering.
    /// </summary>
    public async Task<IReadOnlyList<long>> FireAllOnceAsync(CancellationToken cancellationToken)
    {
        if (JobTypes.Count == 0)
        {
            return [];
        }

        var scheduler = await services.GetRequiredKeyedService<ISchedulerFactory>(QuartzRegistration.SchedulerName)
            .GetScheduler(cancellationToken);
        var headers = await scheduler.QueryTriggers(new TriggerQuery { Take = PagedQuery.All }, cancellationToken);
        TriggerKey[] keys = [.. headers.Items.Where(header => IsOwnOutboxJobTrigger(header.Key, header.JobKey)).Select(header => header.Key)];
        var triggers = keys.Length == 0 ? [] : await scheduler.GetTriggers(keys, cancellationToken);

        var jobTriggers = triggers
            .Select(trigger => (Trigger: trigger, JobId: StaleJobTriggers.JobIdOf(trigger)))
            .Where(entry => entry.JobId is not null)
            .OrderBy(entry => entry.JobId);
        List<long> fired = [];
        foreach (var (trigger, jobId) in jobTriggers)
        {
            await FireAsync(scheduler, trigger, cancellationToken);
            fired.Add(jobId!.Value);
        }

        return fired;
    }

    /// <summary>Throws unless every job in <paramref name="jobIds"/> completed.</summary>
    /// <exception cref="InvalidOperationException">A job ended in another status, or is still waiting for its next attempt.</exception>
    public async Task EnsureCompletedAsync(IReadOnlyCollection<long> jobIds, CancellationToken cancellationToken)
    {
        var unfinished = await DescribeUnfinishedAsync(jobIds, cancellationToken);
        if (unfinished.Length > 0)
        {
            throw new InvalidOperationException($"Outbox jobs did not complete: {unfinished}");
        }
    }

    /// <summary>
    /// The id of the newest job of any type, or 0 when there is none or the host runs no job; a later job has a greater id.
    /// </summary>
    public async Task<long> NewestJobIdAsync(CancellationToken cancellationToken)
    {
        if (JobTypes.Count == 0)
        {
            return 0;
        }

        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IJobsDbContext>().BackgroundJobs
            .IgnoreQueryFilters()
            .MaxAsync(job => (long?)job.Id, cancellationToken) ?? 0;
    }

    /// <summary>Throws when a job of <see cref="JobTypes"/> newer than <paramref name="newestBefore"/> has not finished.</summary>
    /// <exception cref="InvalidOperationException">Such a job is pending, running, or waiting for its retry.</exception>
    public async Task EnsureNoneLeftSinceAsync(long newestBefore, CancellationToken cancellationToken)
    {
        if (JobTypes.Count == 0)
        {
            return;
        }

        string[] jobTypes = [.. JobTypes];
        await using var scope = services.CreateAsyncScope();
        var left = await scope.ServiceProvider.GetRequiredService<IJobsDbContext>().BackgroundJobs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(job => job.Id > newestBefore && jobTypes.Contains(job.JobType)
                && (job.Status == JobStatus.Pending || job.Status == JobStatus.Processing || job.Status == JobStatus.Retrying))
            .OrderBy(job => job.Id)
            .Select(job => $"job {job.Id} ({job.JobType}) is {job.Status}")
            .ToListAsync(cancellationToken);
        if (left.Count > 0)
        {
            throw new InvalidOperationException($"Outbox jobs were left unfinished: {string.Join("; ", left)}");
        }
    }

    /// <summary>The jobs in <paramref name="jobIds"/> that have not completed, with status and error; empty when none.</summary>
    public async Task<string> DescribeUnfinishedAsync(IReadOnlyCollection<long> jobIds, CancellationToken cancellationToken)
    {
        if (jobIds.Count == 0)
        {
            return string.Empty;
        }

        await using var scope = services.CreateAsyncScope();
        var unfinished = await scope.ServiceProvider.GetRequiredService<IJobsDbContext>().BackgroundJobs
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(job => jobIds.Contains(job.Id) && job.Status != JobStatus.Completed)
            .Select(job => $"job {job.Id} ({job.JobType}) is {job.Status}: {job.ErrorMessage}")
            .ToListAsync(cancellationToken);
        return string.Join("; ", unfinished);
    }

    private bool IsOwnOutboxJobTrigger(TriggerKey trigger, JobKey job) =>
        job.Group == QuartzRegistration.JobGroup && JobTypes.Contains(job.Name) && trigger.Group == job.Name;

    private async Task FireAsync(IScheduler scheduler, ITrigger trigger, CancellationToken cancellationToken)
    {
        var bundle = new TriggerFiredBundle
        {
            JobDetail = QuartzRegistration.DurableJobFor(trigger.JobKey.Name),
            Trigger = (IOperableTrigger)trigger,
            Recovering = false,
            FireTimeUtc = DateTimeOffset.UtcNow,
            ScheduledFireTimeUtc = trigger.StartTimeUtc,
            PreviousFireTimeUtc = null,
            NextFireTimeUtc = null,
        };

        await using (var scope = services.CreateAsyncScope())
        {
            var execution = ActivatorUtilities.CreateInstance<BackgroundJobExecution>(scope.ServiceProvider);
            await execution.Execute(new JobExecutionContextImpl(scheduler, bundle, execution, null!), cancellationToken);
        }

        if (await scheduler.GetTrigger(trigger.Key, cancellationToken) is { } stored && stored.StartTimeUtc == trigger.StartTimeUtc)
        {
            await scheduler.UnscheduleJob(trigger.Key, cancellationToken);
        }
    }
}
