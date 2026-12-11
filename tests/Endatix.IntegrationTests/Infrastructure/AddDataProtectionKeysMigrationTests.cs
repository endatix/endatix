using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.IntegrationTests;

/// <summary>
/// An identity schema from before the shared key ring gets the <c>identity.DataProtectionKeys</c> table on upgrade. The
/// test rolls the schema back, so it runs on a database of its own.
/// </summary>
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P0")]
public sealed class AddDataProtectionKeysMigrationTests : IAsyncLifetime
{
    private const string MIGRATION_NAME = "AddDataProtectionKeys";

    private readonly DatabaseInfrastructureFixture _database = new();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => _database.InitializeAsync();

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    [Fact]
    public async Task Migrate_FromTheIdentitySchemaBeforeIt_CreatesTheKeyTable()
    {
        // Arrange
        var services = IntegrationCoreMigrationTestHelper.BuildServiceProvider(_database.ConnectionString, _database.Provider);
        await using var disposeServices = (IAsyncDisposable)services;
        await services.ApplyDbMigrationsAsync(NullLogger.Instance, Cancellation);
        using var scope = services.CreateScope();
        var identityDb = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var migrator = identityDb.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration(identityDb), Cancellation);
        var existedBefore = await KeyTableExistsAsync();

        // Act
        await migrator.MigrateAsync(cancellationToken: Cancellation);

        // Assert
        existedBefore.Should().BeFalse();
        (await KeyTableExistsAsync()).Should().BeTrue();
    }

    private Task<bool> KeyTableExistsAsync() =>
        IntegrationDbAssert.TableExistsAsync(_database.ConnectionString, _database.Provider, "identity", "DataProtectionKeys", Cancellation);

    private static string PreviousMigration(AppIdentityDbContext db)
    {
        var all = db.Database.GetMigrations().ToList();
        var index = all.FindIndex(id => id.EndsWith("_" + MIGRATION_NAME, StringComparison.Ordinal));
        index.Should().BePositive();
        return all[index - 1];
    }
}
