using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.DataProtection;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.IntegrationTests;

/// <summary>
/// API instances that start together on an empty key table must share one Data Protection key: an instance reloads its
/// ring for an unknown key only in its first two minutes, so a key of its own would make the others' links fail there
/// for up to a day. Each test runs on a database of its own, so its key table starts empty.
/// </summary>
[Collection(nameof(DbIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P0")]
public sealed class DataProtectionFirstKeyTests : IAsyncLifetime
{
    private const int INSTANCES = 4;
    private const int RACING_INSTANCES = 8;

    private readonly DatabaseInfrastructureFixture _database = new();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _database.InitializeAsync();

        // The host that migrated the template database created a key, which every copy holds.
        var services = IntegrationCoreMigrationTestHelper.BuildServiceProvider(_database.ConnectionString, _database.Provider);
        await using var disposeServices = (IAsyncDisposable)services;
        await DeleteKeysAsync(services);
    }

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    [Fact]
    public async Task Startup_migrations_on_an_empty_key_table_create_one_key()
    {
        // Arrange
        var instances = Enumerable.Range(0, INSTANCES).Select(_ => Instance()).ToList();

        // Act
        await Task.WhenAll(instances.Select(instance => Task.Run(
            () => instance.ApplyDbMigrationsAsync(NullLogger.Instance, Cancellation), Cancellation)));

        // Assert
        (await KeyCountAsync(instances[0])).Should().Be(1);
        foreach (var instance in instances)
        {
            await ((IAsyncDisposable)instance).DisposeAsync();
        }
    }

    [Fact]
    public async Task Instances_that_check_the_key_table_at_once_create_one_key()
    {
        // Arrange
        var instances = Enumerable.Range(0, RACING_INSTANCES).Select(_ => Instance()).ToList();
        await instances[0].ApplyDbMigrationsAsync(NullLogger.Instance, Cancellation);
        await DeleteKeysAsync(instances[0]);
        using var start = new Barrier(RACING_INSTANCES);

        // Act
        await Task.WhenAll(instances.Select(instance => Task.Run(async () =>
        {
            using var scope = instance.CreateScope();
            start.SignalAndWait(Cancellation);
            await DataProtectionFirstKey.EnsureAsync(scope.ServiceProvider, Cancellation);
        }, Cancellation)));

        // Assert
        (await KeyCountAsync(instances[0])).Should().Be(1);
        foreach (var instance in instances)
        {
            await ((IAsyncDisposable)instance).DisposeAsync();
        }
    }

    [Fact]
    public async Task Startup_migrations_keep_an_existing_key()
    {
        // Arrange
        var first = Instance();
        await first.ApplyDbMigrationsAsync(NullLogger.Instance, Cancellation);
        var second = Instance();

        // Act
        await second.ApplyDbMigrationsAsync(NullLogger.Instance, Cancellation);

        // Assert
        (await KeyCountAsync(second)).Should().Be(1);
        await ((IAsyncDisposable)first).DisposeAsync();
        await ((IAsyncDisposable)second).DisposeAsync();
    }

    private IServiceProvider Instance() =>
        IntegrationCoreMigrationTestHelper.BuildServiceProvider(
            _database.ConnectionString,
            _database.Provider,
            services => services.AddEndatixDataProtection(new ConfigurationBuilder().Build()));

    private static async Task DeleteKeysAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>().DataProtectionKeys.ExecuteDeleteAsync(Cancellation);
    }

    private static async Task<int> KeyCountAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>().DataProtectionKeys.CountAsync(Cancellation);
    }
}
