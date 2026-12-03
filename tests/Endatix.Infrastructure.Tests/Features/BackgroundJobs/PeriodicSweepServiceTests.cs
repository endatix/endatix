using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Infrastructure.Tests.Features.ReCaptcha;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Tests.Features.BackgroundJobs;

public sealed class PeriodicSweepServiceTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ExecuteAsync_AfterTheFirstDelay_SweepsOncePerIntervalInItsOwnScope()
    {
        // Arrange
        CountingSweep.Reset(failures: 0);
        await using var host = Host(out var service, out _);

        // Act
        await service.StartAsync(TestContext.Current.CancellationToken);
        await CountingSweep.ReachedAsync(3, Patience);
        await service.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        CountingSweep.Scopes.Distinct().Should().HaveCountGreaterThanOrEqualTo(3, "each run resolves the sweep in a new scope");
    }

    [Fact]
    public async Task ExecuteAsync_WhenASweepThrows_LogsItAndSweepsAgainNextInterval()
    {
        // Arrange
        CountingSweep.Reset(failures: 1);
        await using var host = Host(out var service, out var logger);

        // Act
        await service.StartAsync(TestContext.Current.CancellationToken);
        await CountingSweep.ReachedAsync(2, Patience);
        await service.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public async Task ExecuteAsync_BeforeTheFirstDelay_DoesNotSweep()
    {
        // Arrange
        CountingSweep.Reset(failures: 0);
        await using var host = Host(out var service, out _, firstRunDelay: TimeSpan.FromSeconds(30));

        // Act
        await service.StartAsync(TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
        await service.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        CountingSweep.Runs.Should().Be(0);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 0)]
    [InlineData(0, -1)]
    public void Schedule_WithANegativeDelayOrANonPositiveInterval_Throws(int firstRunDelaySeconds, int intervalSeconds)
    {
        // Act
        var create = () => new PeriodicSweepSchedule(
            TimeSpan.FromSeconds(firstRunDelaySeconds), TimeSpan.FromSeconds(intervalSeconds), "test sweep");

        // Assert
        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static ServiceProvider Host(
        out TestSweepService service,
        out RecordingLogger<TestSweepService> logger,
        TimeSpan? firstRunDelay = null)
    {
        ServiceCollection services = new();
        services.AddScoped<CountingSweep>();
        var provider = services.BuildServiceProvider();
        logger = new RecordingLogger<TestSweepService>();
        service = new TestSweepService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            logger,
            new PeriodicSweepSchedule(firstRunDelay ?? TimeSpan.Zero, Tick, "test sweep"));
        return provider;
    }

    private sealed class TestSweepService(IServiceScopeFactory scopes, ILogger logger, PeriodicSweepSchedule schedule)
        : PeriodicSweepService<CountingSweep>(scopes, logger, schedule);

    private sealed class CountingSweep : IPeriodicSweep
    {
        private static readonly Lock Gate = new();
        private static int _failures;
        private static TaskCompletionSource _reached = new();
        private static int _target;
        private readonly Guid _scope = Guid.NewGuid();

        public static List<Guid> Scopes { get; } = [];

        public static int Runs
        {
            get
            {
                lock (Gate)
                {
                    return Scopes.Count;
                }
            }
        }

        public static void Reset(int failures)
        {
            lock (Gate)
            {
                Scopes.Clear();
                _failures = failures;
                _target = int.MaxValue;
                _reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public static Task ReachedAsync(int runs, TimeSpan patience)
        {
            lock (Gate)
            {
                _target = runs;
                if (Scopes.Count >= runs)
                {
                    _reached.TrySetResult();
                }
            }

            return _reached.Task.WaitAsync(patience);
        }

        public Task SweepAsync(CancellationToken cancellationToken)
        {
            lock (Gate)
            {
                Scopes.Add(_scope);
                if (Scopes.Count >= _target)
                {
                    _reached.TrySetResult();
                }

                if (_failures > 0)
                {
                    _failures--;
                    throw new InvalidOperationException("sweep failed");
                }
            }

            return Task.CompletedTask;
        }
    }
}
