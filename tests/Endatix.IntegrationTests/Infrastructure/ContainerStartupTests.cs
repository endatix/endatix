using DotNet.Testcontainers.Containers;
using Endatix.IntegrationTests.Shared;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

namespace Endatix.IntegrationTests;

/// <summary>
/// A database container that dies during startup is reported with why it stopped and is removed, so the next start
/// under the same name reports the same failure instead of a Docker name conflict (endatix#2153).
/// </summary>
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
public sealed class ContainerStartupTests
{
    private const string StandInLog = "stand-in: the database exits during startup";
    private const int StandInExitCode = 3;

    [Fact]
    public async Task Container_that_exits_during_startup_is_reported_with_why_and_frees_its_name()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var provider = IntegrationDatabaseSettings.FromEnvironment().Provider;
        var name = $"endatix-startup-test-{Guid.NewGuid():N}";

        // Act: two fixtures of one run start the session's container under the same name.
        var first = await Record.ExceptionAsync(() => ContainerStartup.StartAsync(StandIn(provider, name), name, ct));
        var second = await Record.ExceptionAsync(() => ContainerStartup.StartAsync(StandIn(provider, name), name, ct));

        // Assert: the second start reports the first one's failure, not the name the dead container still holds.
        second.Should().NotBeNull();
        second!.Message.Should().NotContain("already in use")
            .And.Contain($"exit code {StandInExitCode}");
        first.Should().NotBeNull();
        first!.Message.Should().Contain(name)
            .And.Contain($"exit code {StandInExitCode}")
            .And.Contain(StandInLog);
    }

    // The provider's own image and wait strategy, with an entrypoint that logs a line and exits before the database
    // is ready: the wait strategy then finds the container stopped, as it did on CI.
    private static IContainer StandIn(TestDatabaseProvider provider, string name)
    {
        string[] exitDuringStartup = ["/bin/sh", "-c", $"echo '{StandInLog}'; sleep 2; exit {StandInExitCode}"];
        return provider switch
        {
            TestDatabaseProvider.SqlServer => new MsSqlBuilder(EndatixTestcontainers.DefaultSqlServerImage)
                .WithName(name).WithEntrypoint(exitDuringStartup).WithCommand().Build(),
            _ => new PostgreSqlBuilder(EndatixTestcontainers.DefaultPostgreSqlImage)
                .WithName(name).WithEntrypoint(exitDuringStartup).WithCommand().Build(),
        };
    }
}
