using Endatix.Persistence.SqlServer.Builders;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Tests.Persistence;

public class PooledIsolationLevelTests
{
    // Setting the switch where the host has not is proven by an integration test: a switch cannot be unset again.
    [Fact]
    public void Constructor_WhenTheHostTurnedTheResetOff_KeepsItOff()
    {
        // Arrange
        AppContext.SetSwitch(SqlServerPersistenceBuilder.ISOLATION_LEVEL_RESET_SWITCH, false);

        // Act
        _ = new SqlServerPersistenceBuilder(new ServiceCollection());

        // Assert
        AppContext.TryGetSwitch(SqlServerPersistenceBuilder.ISOLATION_LEVEL_RESET_SWITCH, out var isOn).Should().BeTrue();
        isOn.Should().BeFalse();
    }
}
