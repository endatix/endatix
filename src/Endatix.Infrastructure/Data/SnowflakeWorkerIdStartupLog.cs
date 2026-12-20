using Endatix.Framework.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Data;

/// <summary>
/// Logs the Snowflake worker id at startup, so an operator can check that each instance writing to the same
/// database has its own. Logs before any hosted service starts, so migrations and seeding, which mint ids, come after it.
/// </summary>
internal sealed partial class SnowflakeWorkerIdStartupLog(
    IOptions<DataOptions> options,
    ILoggerFactory loggerFactory) : IHostedLifecycleService
{
    /// <summary>
    /// The log category. Fixed, not the class name, so a host that raises the <c>Endatix</c> level above
    /// Information can still turn this one line on.
    /// </summary>
    public const string LogCategory = "Endatix.SnowflakeWorkerId";

    private readonly ILogger _logger = loggerFactory.CreateLogger(LogCategory);

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        var workerId = options.Value.SnowflakeWorkerId;
        LogWorkerIdInUse(_logger, workerId);
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.SnowflakeWorkerIdInUse,
        Level = LogLevel.Information,
        Message = "Snowflake worker id in use: {SnowflakeWorkerId}")]
    private static partial void LogWorkerIdInUse(ILogger logger, int snowflakeWorkerId);
}
