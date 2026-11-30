using System.Data.Common;
using Endatix.Core.Abstractions;
using Endatix.Framework.Modules;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Audience.Domain;
using Endatix.Modules.Audience.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.IntegrationTests;

[Collection(nameof(DbIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
public sealed class ModuleConnectionTests(DbIntegrationFixture fixture)
{
    [Fact]
    public async Task ModuleRegistration_WithNamedConnection_MigratesReadsAndWritesInSelectedDatabase()
    {
        // Arrange
        await fixture.Checkpoint.ResetAsync(fixture.ConnectionString, fixture.Provider, TestContext.Current.CancellationToken);
        await using DatabaseInfrastructureFixture moduleDatabase = new();
        await moduleDatabase.InitializeAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection_DbProvider"] = fixture.Provider.ToString(),
            ["ConnectionStrings:DefaultConnection"] = fixture.ConnectionString,
            ["ConnectionStrings:ModuleStore"] = moduleDatabase.ConnectionString
        }).Build();

        // Act & Assert
        if (fixture.Provider == TestDatabaseProvider.PostgreSql)
        {
            await VerifyModuleAsync<AudiencePostgreSqlDbContext>(configuration, moduleDatabase);
        }
        else
        {
            await VerifyModuleAsync<AudienceSqlServerDbContext>(configuration, moduleDatabase);
        }
    }

    private static async Task VerifyModuleAsync<TContext>(IConfiguration configuration, DatabaseInfrastructureFixture moduleDatabase)
        where TContext : AudienceDbContextBase
    {
        var token = TestContext.Current.CancellationToken;
        await using var named = Register<TContext>(configuration, options =>
        {
            AudiencePersistence.ConfigureDbContextOptions(options);
            options.ConnectionStringName = "ModuleStore";
        });
        await using var scope = named.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TContext>();
        AssertDatabase(context, moduleDatabase.ConnectionString);

        // The fixture starts as a migrated copy. Roll back only the module on its private copy.
        await context.Database.MigrateAsync(Migration.InitialDatabase, token);
        (await HasSettingsTableAsync(moduleDatabase, token)).Should().BeFalse();
        var contributor = scope.ServiceProvider.GetRequiredService<IDbContextMigrationContributor>();
        await contributor.MigrateAsync(scope.ServiceProvider, NullLogger.Instance, token);
        (await HasSettingsTableAsync(moduleDatabase, token)).Should().BeTrue();

        const long tenantId = 197401;
        context.AudienceSettings.Add(new AudienceSettings(tenantId) { Id = tenantId });
        await context.SaveChangesAsync(token);
        context.ChangeTracker.Clear();
        (await context.AudienceSettings.AnyAsync(row => row.TenantId == tenantId, token)).Should().BeTrue();

        await using var shared = Register<TContext>(configuration, AudiencePersistence.ConfigureDbContextOptions);
        await using var sharedScope = shared.CreateAsyncScope();
        var sharedContext = sharedScope.ServiceProvider.GetRequiredService<TContext>();
        AssertDatabase(sharedContext, configuration.GetConnectionString("DefaultConnection")!);
        (await sharedContext.AudienceSettings.AnyAsync(row => row.TenantId == tenantId, token)).Should().BeFalse();
    }

    private static void AssertDatabase(DbContext context, string expectedConnectionString)
    {
        var actual = context.Database.GetDbConnection();
        using var expected = DbProviderFactories.GetFactory(actual)!.CreateConnection()!;
        expected.ConnectionString = expectedConnectionString;
        actual.Database.Should().Be(expected.Database);
    }

    private static Task<bool> HasSettingsTableAsync(DatabaseInfrastructureFixture database, CancellationToken token) =>
        IntegrationDbAssert.TableExistsAsync(database.ConnectionString, database.Provider, AudiencePersistence.Schema, "Settings", token);

    private static ServiceProvider Register<TContext>(IConfiguration configuration, Action<ModuleDbContextOptions> configure)
        where TContext : AudienceDbContextBase
    {
        ServiceCollection services = new();
        services.AddSingleton<ITenantContext>(IntegrationTenantContext.Bypass);
        new EndatixModuleBuilder(services, configuration).AddDbContextWithMigrations<TContext>(configure);
        return services.BuildServiceProvider();
    }
}
