using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.BackgroundJobs;

/// <summary>
/// Clean-up a module runs on a schedule: ending work that stalled, deleting what it no longer keeps.
/// </summary>
[Experimental("ENDATIX0007")]
public interface IPeriodicSweep
{
    /// <summary>Runs one sweep.</summary>
    Task SweepAsync(CancellationToken cancellationToken);
}

/// <summary>When a <see cref="PeriodicSweepService{TSweep}"/> runs, and how its failure log names it.</summary>
/// <param name="FirstRunDelay">The wait after start before the first run.</param>
/// <param name="Interval">The wait between runs.</param>
/// <param name="Name">Names the sweep in the failure log: "The {Name} failed."</param>
[Experimental("ENDATIX0007")]
public sealed record PeriodicSweepSchedule(TimeSpan FirstRunDelay, TimeSpan Interval, string Name)
{
    /// <summary>The longest wait <see cref="Task.Delay(TimeSpan)"/> and <see cref="PeriodicTimer"/> accept, about 49.7 days.</summary>
    public static readonly TimeSpan LongestWait = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>Zero up to <see cref="LongestWait"/>: anything else would stop the host when the service starts.</summary>
    public TimeSpan FirstRunDelay { get; } = FirstRunDelay >= TimeSpan.Zero && FirstRunDelay <= LongestWait
        ? FirstRunDelay
        : throw new ArgumentOutOfRangeException(nameof(FirstRunDelay), FirstRunDelay, "The first run must be from the start up to about 49 days after it.");

    /// <summary>One millisecond up to <see cref="LongestWait"/>: a timer refuses anything else, after the first run.</summary>
    public TimeSpan Interval { get; } = Interval >= TimeSpan.FromMilliseconds(1) && Interval <= LongestWait
        ? Interval
        : throw new ArgumentOutOfRangeException(nameof(Interval), Interval, "The interval between runs must be from 1 ms up to about 49 days.");
}

/// <summary>
/// Runs <typeparamref name="TSweep"/> on every node, on its <see cref="PeriodicSweepSchedule"/>, each run in its own
/// scope. A failed run is logged and the next one runs on time, so a sweep must be safe to run on several nodes at
/// once.
/// </summary>
[Experimental("ENDATIX0007")]
public abstract class PeriodicSweepService<TSweep>(
    IServiceScopeFactory scopes,
    ILogger logger,
    PeriodicSweepSchedule schedule) : BackgroundService
    where TSweep : IPeriodicSweep
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(schedule.FirstRunDelay, stoppingToken);
            using PeriodicTimer timer = new(schedule.Interval);
            do
            {
                await SweepOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
    }

    private async Task SweepOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TSweep>().SweepAsync(stoppingToken);
        }
        // A sweep's own cancellation, such as a request timeout, is a failed run; only the host's stop ends the loop.
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogError(ex, "The {Sweep} failed.", schedule.Name);
        }
    }
}
