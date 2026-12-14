using Endatix.Framework.Logging;
using Endatix.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Tests.Data;

public class SnowflakeWorkerIdStartupLogTests
{
    [Fact]
    public async Task StartingAsync_ConfiguredWorkerId_LogsItOnceUnderTheFixedCategory()
    {
        // Arrange
        var entries = new List<string>();
        using var loggerFactory = LoggerFactory.Create(logging => logging.AddProvider(new RecordingProvider(entries)));
        var startupLog = new SnowflakeWorkerIdStartupLog(
            Options.Create(new DataOptions { SnowflakeWorkerId = 7 }),
            loggerFactory);

        // Act
        await startupLog.StartingAsync(TestContext.Current.CancellationToken);
        await startupLog.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        entries.Should().Equal(
            $"{SnowflakeWorkerIdStartupLog.LogCategory}|Information|{EndatixEventIds.Hosting.SnowflakeWorkerIdInUse}|Snowflake worker id in use: 7");
    }

    [Fact]
    public async Task HostStart_ServiceRegisteredBeforeIt_LogsTheWorkerIdFirst()
    {
        // Arrange
        var entries = new List<string>();
        using var host = new HostBuilder()
            .ConfigureLogging(logging => logging.ClearProviders().AddProvider(new RecordingProvider(entries)))
            .ConfigureServices(services =>
            {
                services.Configure<DataOptions>(options => options.SnowflakeWorkerId = 3);
                services.AddHostedService<IdMintingService>();
                services.AddHostedService<SnowflakeWorkerIdStartupLog>();
            })
            .Build();

        // Act
        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        entries.Where(entry => entry.StartsWith("Endatix.", StringComparison.Ordinal) || entry.StartsWith(nameof(IdMintingService), StringComparison.Ordinal))
            .Should().Equal(
                $"{SnowflakeWorkerIdStartupLog.LogCategory}|Information|{EndatixEventIds.Hosting.SnowflakeWorkerIdInUse}|Snowflake worker id in use: 3",
                $"{nameof(IdMintingService)}|Information|0|minting ids");
    }

    private sealed class IdMintingService(ILoggerFactory loggerFactory) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            loggerFactory.CreateLogger(nameof(IdMintingService)).Log(LogLevel.Information, "minting ids");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingProvider(List<string> entries) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new RecordingLogger(categoryName, entries);

        public void Dispose()
        {
        }

        private sealed class RecordingLogger(string category, List<string> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (entries)
                {
                    entries.Add($"{category}|{logLevel}|{eventId.Id}|{formatter(state, exception)}");
                }
            }
        }
    }
}
