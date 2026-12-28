using Endatix.Persistence.SqlServer.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Tests.Persistence;

public class PooledIsolationLevelTests
{
    // Setting the switch where the host has not is proven by an integration test: a switch cannot be unset again.
    [Fact]
    public void Constructor_WhenTheHostTurnedTheResetOff_KeepsItOffAndLogsIt()
    {
        // Arrange
        AppContext.SetSwitch(SqlServerPersistenceBuilder.ISOLATION_LEVEL_RESET_SWITCH, false);
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(LogLevel.Debug).Returns(true);
        var loggers = Substitute.For<ILoggerFactory>();
        loggers.CreateLogger(Arg.Any<string>()).Returns(logger);

        // Act
        _ = new SqlServerPersistenceBuilder(new ServiceCollection(), loggers);

        // Assert
        AppContext.TryGetSwitch(SqlServerPersistenceBuilder.ISOLATION_LEVEL_RESET_SWITCH, out var isOn).Should().BeTrue();
        isOn.Should().BeFalse();
        logger.ReceivedCalls().Should().ContainSingle(call => call.GetMethodInfo().Name == nameof(ILogger.Log));
    }
}
