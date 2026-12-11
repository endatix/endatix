using Endatix.Framework.Logging;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Tests.Features.ReCaptcha;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Tests.Data;

public class SnowflakeWorkerIdStartupLogTests
{
    [Fact]
    public async Task StartAsync_ConfiguredWorkerId_LogsItOnce()
    {
        // Arrange
        var logger = new RecordingLogger<SnowflakeWorkerIdStartupLog>();
        var startupLog = new SnowflakeWorkerIdStartupLog(
            Options.Create(new DataOptions { SnowflakeWorkerId = 7 }),
            logger);

        // Act
        await startupLog.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        logger.Entries.Should().Equal((LogLevel.Information, EndatixEventIds.Hosting.SnowflakeWorkerIdInUse));
        logger.Messages.Should().ContainSingle().Which.Should().Be("Snowflake worker id in use: 7");
    }
}
