using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.BackgroundJobs;

/// <summary>
/// Clean-up a module runs on a schedule: ending work that stalled, deleting what it no longer keeps.
/// </summary>
public interface IPeriodicSweep
{
    /// <summary>Runs one sweep.</summary>
    Task SweepAsync(CancellationToken cancellationToken);
}

/// <summary>When a <see cref="PeriodicSweepService{TSweep}"/> runs, and how its failure log names it.</summary>
/// <param name="FirstRunDelay">The wait after start before the first run.</param>
/// <param name="Interval">The wait between runs.</param>
/// <param name="Name">Names the sweep in the failure log: "The {Name} failed."</param>
public sealed record PeriodicSweepSchedule(TimeSpan FirstRunDelay, TimeSpan Interval, string Name)
{
    /// <summary>Not negative: a negative wait would stop the host when the service starts.</summary>
    public TimeSpan FirstRunDelay { get; } = FirstRunDelay >= TimeSpan.Zero
        ? FirstRunDelay
        : throw new ArgumentOutOfRangeException(nameof(FirstRunDelay), FirstRunDelay, "The first run cannot be before the start.");

    /// <summary>Positive: a timer cannot tick every zero or negative interval.</summary>
    public TimeSpan Interval { get; } = Interval > TimeSpan.Zero
        ? Interval
        : throw new ArgumentOutOfRangeException(nameof(Interval), Interval, "The interval between runs must be positive.");
}

/// <summary>
/// Runs <typeparamref name="TSweep"/> on every node, on its <see cref="PeriodicSweepSchedule"/>, each run in its own
/// scope. A failed run is logged and the next one runs on time, so a sweep must be safe to run on several nodes at
/// once.
/// </summary>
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
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The {Sweep} failed.", schedule.Name);
        }
    }
}
