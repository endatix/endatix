using Endatix.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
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

    private static DatabaseMigrationService CreateService(IServiceProvider provider, bool enableAutoMigrations) =>
        new(
            provider,
            Options.Create(new DataOptions { EnableAutoMigrations = enableAutoMigrations }),
            NullLogger<DatabaseMigrationService>.Instance);
}
