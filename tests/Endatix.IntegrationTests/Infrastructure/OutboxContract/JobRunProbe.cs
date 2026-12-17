using System.Collections.Concurrent;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Infrastructure.Result;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

/// <summary>
/// Watches every job handler run on a contract host: what it returned or threw, the warnings it logged, and the
/// boundaries it crossed (a database command or a provider call), and stops the host at one of those boundaries.
/// </summary>
internal sealed class JobRunProbe
{
    private static readonly AsyncLocal<JobRun?> _running = new();

    private readonly ConcurrentQueue<JobRun> _runs = new();
    private readonly ConcurrentQueue<string> _unattributedWarnings = new();
    private StopPoint? _stop;
    private Snapshots? _snapshots;

    /// <summary>The run whose handler the calling code runs in, when it is one of this probe's.</summary>
    public JobRun? Current => _running.Value is { } run && ReferenceEquals(run.Probe, this) ? run : null;

    public IReadOnlyCollection<JobRun> Runs => _runs;

    /// <summary>Warnings and errors logged outside any handler run, such as by the job runner itself.</summary>
    public IReadOnlyCollection<string> UnattributedWarnings => _unattributedWarnings;

    public IEnumerable<JobRun> RunsOf(string jobType) => _runs.Where(run => run.Context.JobType == jobType);

    /// <summary>Stops the host at the given boundary of the next run of the job type, counting from 1.</summary>
    public void StopAt(string jobType, int boundary, Action stopHost) =>
        Volatile.Write(ref _stop, new StopPoint(jobType, boundary, stopHost));

    /// <summary>Takes the side effects before and after the next run of the job type.</summary>
    public void SnapshotAround(string jobType, Func<Task<SideEffects>> take) =>
        Volatile.Write(ref _snapshots, new Snapshots(jobType, take));

    /// <summary>
    /// Counts a boundary of the current run; returns true when the host was stopped here, after which the run's token
    /// is cancelled.
    /// </summary>
    public bool CrossBoundary()
    {
        if (Current is not { } run)
        {
            return false;
        }

        var crossed = run.Cross();
        if (Volatile.Read(ref _stop) is not { } stop || stop.JobType != run.Context.JobType || stop.Boundary != crossed)
        {
            return false;
        }

        Volatile.Write(ref _stop, null);
        stop.StopHost();
        return true;
    }

    public void Log(LogLevel level, string message)
    {
        if (Current is { } run)
        {
            run.Warnings.Enqueue($"{level}: {message}");
        }
        else
        {
            _unattributedWarnings.Enqueue($"{level}: {message}");
        }
    }

    internal async Task<Result> RunAsync(IBackgroundJobHandler handler, BackgroundJobContext context, CancellationToken cancellationToken)
    {
        var run = new JobRun(this, context);
        _runs.Enqueue(run);
        var snapshots = TakeSnapshots(context.JobType);
        run.Before = snapshots is null ? null : await snapshots.Take();
        _running.Value = run;
        try
        {
            var result = await handler.ExecuteAsync(context, cancellationToken);
            run.Result = result;
            return result;
        }
        catch (Exception exception)
        {
            run.Thrown = exception;
            throw;
        }
        finally
        {
            _running.Value = null;
            run.After = snapshots is null ? null : await snapshots.Take();
        }
    }

    private Snapshots? TakeSnapshots(string jobType) =>
        Volatile.Read(ref _snapshots) is { } snapshots && snapshots.JobType == jobType
            ? Interlocked.CompareExchange(ref _snapshots, null, snapshots) == snapshots ? snapshots : null
            : null;

    private sealed record StopPoint(string JobType, int Boundary, Action StopHost);

    private sealed record Snapshots(string JobType, Func<Task<SideEffects>> Take);
}

/// <summary>One run of a job's handler, as the probe saw it.</summary>
internal sealed class JobRun(JobRunProbe probe, BackgroundJobContext context)
{
    private int _boundaries;

    public JobRunProbe Probe { get; } = probe;

    public BackgroundJobContext Context { get; } = context;

    public int Boundaries => Volatile.Read(ref _boundaries);

    public Result? Result { get; set; }

    public Exception? Thrown { get; set; }

    /// <summary>The side effects before the run, when the probe was asked to take them.</summary>
    public SideEffects? Before { get; set; }

    public SideEffects? After { get; set; }

    public ConcurrentQueue<string> Warnings { get; } = new();

    public int Cross() => Interlocked.Increment(ref _boundaries);

    public string Outcome => Thrown is { } thrown
        ? $"threw {thrown.GetType().Name}: {thrown.Message}"
        : $"returned {Result?.Status}";
}

/// <summary>Runs a job handler under the probe, keyed by the same job type.</summary>
internal sealed class ProbedJobHandler(IBackgroundJobHandler inner, JobRunProbe probe) : IBackgroundJobHandler
{
    public string JobType => inner.JobType;

    public Task<Result> ExecuteAsync(BackgroundJobContext job, CancellationToken cancellationToken) =>
        probe.RunAsync(inner, job, cancellationToken);

    /// <summary>Puts every keyed job handler registered so far under the probe.</summary>
    public static void Wrap(IServiceCollection services)
    {
        var keyed = services
            .Where(descriptor => descriptor.ServiceType == typeof(IBackgroundJobHandler) && descriptor.IsKeyedService)
            .ToList();
        foreach (var descriptor in keyed)
        {
            services.Remove(descriptor);
            services.Add(ServiceDescriptor.DescribeKeyed(
                typeof(IBackgroundJobHandler),
                descriptor.ServiceKey,
                (provider, key) => new ProbedJobHandler(Inner(descriptor, provider, key), provider.GetRequiredService<JobRunProbe>()),
                descriptor.Lifetime));
        }
    }

    private static IBackgroundJobHandler Inner(ServiceDescriptor descriptor, IServiceProvider provider, object? key) =>
        (IBackgroundJobHandler)(descriptor.KeyedImplementationInstance
            ?? descriptor.KeyedImplementationFactory?.Invoke(provider, key)
            ?? ActivatorUtilities.CreateInstance(provider, descriptor.KeyedImplementationType!));
}

/// <summary>Sends the host's warnings and errors to the probe, under the run that logged them.</summary>
internal sealed class ProbeLoggerProvider(JobRunProbe probe) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new ProbeLogger(probe, categoryName);

    public void Dispose()
    {
    }

    private sealed class ProbeLogger(JobRunProbe probe, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                probe.Log(logLevel, $"{category}: {formatter(state, exception)}");
            }
        }
    }
}
