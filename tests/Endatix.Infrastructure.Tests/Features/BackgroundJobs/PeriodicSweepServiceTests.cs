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
        logger.Messages.Should().ContainSingle().Which.Should().Be("The test sweep failed.");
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
    [InlineData(-1_000, 1_000)]
    [InlineData(0, 0)]
    [InlineData(0, -1_000)]
    [InlineData(0, 0.5)]
    [InlineData(60 * 86_400_000.0, 1_000)]
    [InlineData(0, 60 * 86_400_000.0)]
    public void Schedule_OutsideWhatATimerAccepts_Throws(double firstRunDelayMs, double intervalMs)
    {
        // Act
        var create = () => new PeriodicSweepSchedule(
            TimeSpan.FromMilliseconds(firstRunDelayMs), TimeSpan.FromMilliseconds(intervalMs), "test sweep");

        // Assert
        create.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Schedule_AtBothEnds_IsAccepted()
    {
        // Act
        var create = () => new PeriodicSweepSchedule(
            PeriodicSweepSchedule.LongestWait, TimeSpan.FromMilliseconds(1), "test sweep");

        // Assert
        create.Should().NotThrow();
    }

    [Fact]
    public async Task ExecuteAsync_WhenASweepCancelsItselfWhileTheHostRuns_LogsItAndSweepsAgain()
    {
        // Arrange
        CountingSweep.Reset(failures: 1, failure: new OperationCanceledException("the sweep's own timeout"));
        await using var host = Host(out var service, out var logger);

        // Act
        await service.StartAsync(TestContext.Current.CancellationToken);
        await CountingSweep.ReachedAsync(2, Patience);
        await service.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Error);
        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task StopAsync_WhileASweepRuns_EndsWithoutLoggingAFailure()
    {
        // Arrange
        CountingSweep.Reset(failures: 0, blocks: true);
        await using var host = Host(out var service, out var logger);
        await service.StartAsync(TestContext.Current.CancellationToken);
        await CountingSweep.ReachedAsync(1, Patience);

        // Act
        await service.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
        logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Error);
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
        private static Exception _failure = new InvalidOperationException("sweep failed");
        private static bool _blocks;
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

        public static void Reset(int failures, Exception? failure = null, bool blocks = false)
        {
            lock (Gate)
            {
                Scopes.Clear();
                _failures = failures;
                _failure = failure ?? new InvalidOperationException("sweep failed");
                _blocks = blocks;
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

        public async Task SweepAsync(CancellationToken cancellationToken)
        {
            bool blocks;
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
                    throw _failure;
                }

                blocks = _blocks;
            }

            if (blocks)
            {
                // Runs until the host stops, as a long sweep would.
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }
    }
}
