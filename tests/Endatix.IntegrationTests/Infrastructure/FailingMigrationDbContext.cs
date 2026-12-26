using Endatix.Framework.Modules;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>A module's context whose first migration applies and whose second one always fails.</summary>
internal sealed class FailingMigrationDbContext(DbContextOptions<FailingMigrationDbContext> options) : DbContext(options)
{
    public const string APPLIED_MIGRATION = "20260101000000_CreatesATable";
    public const string FAILING_MIGRATION = "20260102000000_ReadsATableThatIsMissing";

    /// <summary>Registers the context and its startup migrations, as a module does.</summary>
    public static void Register(IServiceCollection services, TestDatabaseProvider provider, string connectionString)
    {
        services.AddDbContext<FailingMigrationDbContext>(options => _ = provider == TestDatabaseProvider.PostgreSql
            ? options.UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("FailingMigrationHistory"))
            : options.UseSqlServer(connectionString, sqlServer => sqlServer.MigrationsHistoryTable("FailingMigrationHistory")));
        services.AddSingleton<IDbContextMigrationContributor>(new DbContextMigrationContributor<FailingMigrationDbContext>());
    }

    [DbContext(typeof(FailingMigrationDbContext))]
    [Migration(APPLIED_MIGRATION)]
    internal sealed class CreatesATable : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("""CREATE TABLE "CreatedBeforeTheFailure" ("Id" int NOT NULL)""");
    }

    [DbContext(typeof(FailingMigrationDbContext))]
    [Migration(FAILING_MIGRATION)]
    internal sealed class ReadsATableThatIsMissing : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("""DELETE FROM "TableThatIsMissing" """);
    }
}
