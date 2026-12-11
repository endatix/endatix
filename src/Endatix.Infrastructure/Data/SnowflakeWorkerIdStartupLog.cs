using Endatix.Framework.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Data;

/// <summary>
/// Logs the Snowflake worker id at startup, so an operator can check that each instance writing to the same
/// database has its own.
/// </summary>
internal sealed partial class SnowflakeWorkerIdStartupLog(
    IOptions<DataOptions> options,
    ILogger<SnowflakeWorkerIdStartupLog> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        LogWorkerIdInUse(options.Value.SnowflakeWorkerId);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.SnowflakeWorkerIdInUse,
        Level = LogLevel.Information,
        Message = "Snowflake worker id in use: {SnowflakeWorkerId}")]
    private partial void LogWorkerIdInUse(int snowflakeWorkerId);
}
