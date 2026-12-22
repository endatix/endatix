using Endatix.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Tests.Data;

/// <summary>No context is registered in these tests, so every attempt to migrate throws.</summary>
public sealed class DatabaseMigrationServiceTests
{
    [Fact]
    public async Task StartAsync_MigrationThrows_Rethrows()
    {
        // Arrange
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var service = CreateService(provider, enableAutoMigrations: true);

        // Act
        var start = () => service.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("*AppDbContext is not registered*");
    }

    [Fact]
    public async Task StartAsync_AutoMigrationsDisabled_SkipsMigrations()
    {
        // Arrange
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var service = CreateService(provider, enableAutoMigrations: false);

        // Act
        var start = () => service.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        await start.Should().NotThrowAsync();
    }

    [Fact]
    public async Task StartAsync_StartupTimesOutDuringMigration_Rethrows()
    {
        // Arrange: a startup timeout cancels the start's token while the application itself is not stopping.
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(CancellationToken.None);
        await using var provider = new ServiceCollection().AddSingleton(lifetime).BuildServiceProvider();
        var service = CreateService(provider, enableAutoMigrations: true);

        // Act
        var start = () => service.StartAsync(new CancellationToken(canceled: true));

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>();
    }

    private static DatabaseMigrationService CreateService(IServiceProvider provider, bool enableAutoMigrations) =>
        new(
            provider,
            Options.Create(new DataOptions { EnableAutoMigrations = enableAutoMigrations }),
            NullLogger<DatabaseMigrationService>.Instance);
}
