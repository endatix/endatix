using System.Diagnostics;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Jobs.Runtime;
using Endatix.Modules.Jobs.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Quartz;

namespace Endatix.Modules.Jobs.Tests.Runtime;

/// <summary>The job wrapper wired up for unit tests: a probe handler, a substitute row store and firings.</summary>
internal static class JobExecutionTestHost
{
    public const long TenantA = 101;
    public const long JobId = 42;
    public const string ProbeJobType = "TenantProbe";

    public static readonly ReclaimableJob ProbeJob = new(JobId, ProbeJobType);

    // A refused trigger is tried again within a millisecond, so a test of a store that keeps failing stays fast.
    public static readonly TriggerStoreBackoff QuickTriggerStoreRetries =
        new(TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1));

    public static ServiceProvider Services(
        IBackgroundJobStateRepository repository,
        ObservedRun observed,
        BackgroundJobsOptions? options = null)
    {
        var services = new ServiceCollection();
        if (observed.DeadLetters is { } deadLetters)
        {
            Func<IServiceProvider, IJobDeadLetterHandler> build = _ => deadLetters;
            services.AddKeyedSingleton(ProbeJobType, build);
        }

        services.AddSingleton(QuickWriteRetries);

        services.AddScoped(_ => repository);
        services.AddScoped<ITenantContext>(_ => new FixedTenantContext(0));
        services.AddSingleton(observed);
        services.AddScoped<IBackgroundJobHandler, TenantObservingHandler>();
        services.AddSingleton(provider => JobHandlerRegistry.Build(provider));
        services.AddSingleton(Substitute.For<IDateTimeProvider>());
        services.AddSingleton(Options.Create(options ?? new BackgroundJobsOptions()));
        services.AddSingleton(Substitute.For<IJobMetrics>());
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<Microsoft.Extensions.Logging.ILogger<JobOutcomeRecorder>>(observed.OutcomeLog);
        services.AddSingleton(QuickTriggerStoreRetries);
        services.AddKeyedSingleton(QuartzRegistration.SchedulerName, TimeProvider.System);
        services.AddJobExecution();
        services.AddSingleton(Substitute.For<IJobWakeup>());
        return services.BuildServiceProvider();
    }

    // An outcome write that fails is tried again within a millisecond, as many times as by default, so a test of a
    // write that keeps failing stays fast and counts the same tries.
    public static readonly OutcomeWriteRetries QuickWriteRetries =
        new([.. OutcomeWriteRetries.Default.Delays.Select(_ => TimeSpan.FromMilliseconds(1))]);

    /// <summary>
    /// Every wake-up a retry asks for is refused with <paramref name="failure"/>, as a trigger store that is
    /// down refuses it; the attempt's row write is made, and then rolled back with the transaction.
    /// </summary>
    public static void RefuseWakeups(IServiceProvider provider, IBackgroundJobStateRepository repository, Exception failure)
    {
        repository.RecordFailedAttemptAsync(Arg.Any<AttemptRef>(), Arg.Any<RetryableFailure>(), Arg.Any<CancellationToken>())
            .Returns(true);
        provider.GetRequiredService<IJobWakeup>()
            .RescheduleAndCommitAsync(
                Arg.Any<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction>(),
                Arg.Any<JobWakeup>(),
                Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw failure);
    }

    // An argument matcher, so it is only called inside a call being configured or checked.
    public static JobClaim ClaimOfJob(bool recovering) =>
        Arg.Is<JobClaim>(claim => claim.Job == ProbeJob && claim.Recovering == recovering);

    public static IJobExecutionContext FiringOf(long jobId, string jobType = ProbeJobType)
    {
        var trigger = TriggerBuilder.Create()
            .WithIdentity(jobId.ToString(), jobType)
            .ForJob(jobType, "endatix")
            .WithExecutionGroup(jobType)
            .UsingJobData(BackgroundJobExecution.JobIdKey, jobId.ToString())
            .StartNow()
            .Build();
        var context = Substitute.For<IJobExecutionContext>();
        context.MergedJobDataMap.Returns(new JobDataMap { [BackgroundJobExecution.JobIdKey] = jobId.ToString() });
        context.Recovering.Returns(false);
        context.Trigger.Returns(trigger);
        context.JobDetail.Returns(QuartzRegistration.DurableJobFor(jobType));
        context.Scheduler.Returns(Substitute.For<IScheduler>());
        return context;
    }

    public static IBackgroundJobStateRepository ClaimingRepository(int attempt)
    {
        var repository = Substitute.For<IBackgroundJobStateRepository>();
        repository
            .TryClaimAsync(ClaimOfJob(recovering: false), Arg.Any<CancellationToken>())
            .Returns(new ClaimedJob(JobId, ProbeJobType, TenantA, "{}", attempt, null, JobStatus.Processing, DeferCount: 0));
        return repository;
    }

    // A firing of the job's own trigger, as enqueueing schedules it.
    public static IJobExecutionContext JobTriggerFiringOf(long jobId)
    {
        var context = FiringOf(jobId);
        context.Trigger.Returns(QuartzRegistration.TriggerFor(new JobTriggerSpec(jobId, ProbeJobType)));
        context.Scheduler.Returns(Substitute.For<IScheduler>());
        return context;
    }

    // A firing of the job's trigger as an earlier version stored it, with a scheduler retry policy.
    public static IJobExecutionContext LegacyJobTriggerFiringOf(long jobId)
    {
        var context = FiringOf(jobId);
        context.Trigger.Returns(TriggerBuilder.Create()
            .WithIdentity(jobId.ToString(), ProbeJobType)
            .ForJob(QuartzRegistration.JobKeyFor(ProbeJobType))
            .WithExecutionGroup(ProbeJobType)
            .UsingJobData(BackgroundJobExecution.JobIdKey, jobId.ToString())
            .WithRetryPolicy(RetryPolicy.Exponential(2, TimeSpan.FromSeconds(30), 2.0, TimeSpan.FromSeconds(900)))
            .StartNow()
            .Build());
        return context;
    }

    // The scheduler refuses every trigger for a reason of its own, with the job type's durable job in the store.
    public static void RejectEveryTrigger(IScheduler scheduler)
    {
        scheduler.Exists(Arg.Any<JobKey>(), Arg.Any<CancellationToken>()).Returns(true);
        scheduler
            .ScheduleJob(Arg.Any<ITrigger>(), Arg.Any<ScheduleJobOptions>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<DateTimeOffset>>(_ => throw new SchedulerException("The trigger could not be stored."));
    }

    public static int ScheduleJobCalls(IScheduler scheduler) =>
        scheduler.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IScheduler.ScheduleJob));

    // Waits for what a firing that keeps trying has done, not for a fixed time, so a slow runner only waits longer.
    // Gives up quietly after the patience, so the test's own assertions report what was not reached.
    public static async Task UntilAsync(Func<bool> reached, TimeSpan patience)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(patience.TotalSeconds * Stopwatch.Frequency);
        while (!reached() && Stopwatch.GetTimestamp() < deadline)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5), TestContext.Current.CancellationToken);
        }
    }

    public static IJobExecutionContext RecoveryOf(long jobId)
    {
        var context = FiringOf(jobId);
        context.Recovering.Returns(true);

        // Shaped like the trigger Quartz creates to recover a dead node's firing: its own key and no retry policy.
        context.Trigger.Returns(TriggerBuilder.Create()
            .WithIdentity("recover_node-a_1", SchedulerConstants.DefaultRecoveryGroup)
            .ForJob(QuartzRegistration.JobKeyFor(ProbeJobType))
            .UsingJobData(BackgroundJobExecution.JobIdKey, jobId.ToString())
            .StartNow()
            .Build());
        context.Scheduler.Returns(Substitute.For<IScheduler>());
        return context;
    }
}

internal sealed class ObservedRun
{
    /// <summary>A dead-letter handler registered for the probe's job type.</summary>
    public IJobDeadLetterHandler? DeadLetters { get; init; }

    /// <summary>A dead-letter handler for the probe's job type, as a substitute to check calls on.</summary>
    public static IJobDeadLetterHandler DeadLetterHandler() => Substitute.For<IJobDeadLetterHandler>();

    public long ContextTenantId { get; set; } = -1;

    public long AmbientTenantId { get; set; } = -1;

    /// <summary>The attempt number the handler was given.</summary>
    public int AttemptCount { get; set; }

    /// <summary>What the wrapper logged while it recorded how the attempt ended.</summary>
    public RecordingLogger<JobOutcomeRecorder> OutcomeLog { get; } = new();

    public bool RaiseShutdown { get; init; }

    public bool ThrowAfterShutdown { get; init; }

    public bool Throw { get; init; }

    /// <summary>A failure message the handler returns, rather than succeeding.</summary>
    public string? FailWith { get; init; }

    /// <summary>An outcome the handler returns, rather than succeeding.</summary>
    public JobOutcome? Returns { get; init; }

    /// <summary>The handler returns no outcome at all, breaking its contract.</summary>
    public bool ReturnNoOutcome { get; init; }

    /// <summary>What the handler returns instead of succeeding, if anything.</summary>
    public JobOutcome? Outcome => Returns ?? (FailWith is { } message ? new JobOutcome.Failed(message) : null);

    public bool WaitForCancellation { get; init; }

    public bool HandlerTokenCancelled { get; set; }
}

internal sealed class TenantObservingHandler(ObservedRun observed, ITenantContext ambient, JobsShutdownSignal shutdown)
    : IBackgroundJobHandler
{
    public string JobType => JobExecutionTestHost.ProbeJobType;

    public async Task<JobOutcome> ExecuteAsync(BackgroundJobContext job, CancellationToken cancellationToken)
    {
        observed.ContextTenantId = job.TenantId;
        observed.AmbientTenantId = ambient.TenantId;
        observed.AttemptCount = job.AttemptCount;
        if (observed.RaiseShutdown)
        {
            shutdown.Raise();
        }

        if (observed.Throw)
        {
            throw new InvalidOperationException("Transient failure.");
        }

        if (observed.Outcome is not null || observed.ReturnNoOutcome)
        {
            return observed.Outcome!;
        }

        if (observed.ThrowAfterShutdown)
        {
            throw new OperationCanceledException(shutdown.Token);
        }

        if (observed.WaitForCancellation)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                observed.HandlerTokenCancelled = true;
                throw;
            }
        }

        return JobOutcome.Success;
    }
}
