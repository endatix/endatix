using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.IntegrationTests;

/// <summary>An identity schema from before the shared key ring gets the <c>identity.DataProtectionKeys</c> table on upgrade.</summary>
[Collection(nameof(DbIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P0")]
public sealed class AddDataProtectionKeysMigrationTests(DbIntegrationFixture fixture)
{
    private const string MIGRATION_NAME = "AddDataProtectionKeys";

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migrate_FromTheIdentitySchemaBeforeIt_CreatesTheKeyTable()
    {
        // Arrange
        await fixture.Checkpoint.ResetAsync(fixture.ConnectionString, fixture.Provider, Cancellation);
        var services = IntegrationCoreMigrationTestHelper.BuildServiceProvider(fixture.ConnectionString, fixture.Provider);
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
        IntegrationDbAssert.TableExistsAsync(fixture.ConnectionString, fixture.Provider, "identity", "DataProtectionKeys", Cancellation);

    private static string PreviousMigration(AppIdentityDbContext db)
    {
        var all = db.Database.GetMigrations().ToList();
        var index = all.FindIndex(id => id.EndsWith("_" + MIGRATION_NAME, StringComparison.Ordinal));
        index.Should().BePositive();
        return all[index - 1];
    }
}
