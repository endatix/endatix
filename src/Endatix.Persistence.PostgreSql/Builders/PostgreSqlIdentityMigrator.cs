using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Internal;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql.EntityFrameworkCore.PostgreSQL.Migrations.Internal;

namespace Endatix.Persistence.PostgreSql.Builders;

#pragma warning disable EF1001 // The provider's locked migration plan is available only on its concrete migrator.
internal sealed class PostgreSqlIdentityMigrator(
    IMigrationsAssembly assembly, IHistoryRepository history, IDatabaseCreator creator,
    IMigrationsSqlGenerator generator, IRawSqlCommandBuilder commands, IMigrationCommandExecutor executor,
    IRelationalConnection connection, ISqlGenerationHelper sql, ICurrentDbContext context,
    IModelRuntimeInitializer initializer, IDiagnosticsLogger<DbLoggerCategory.Migrations> logger,
    IRelationalCommandDiagnosticsLogger commandLogger, IDatabaseProvider provider, IMigrationsModelDiffer differ,
    IDesignTimeModel model, IDbContextOptions options, IExecutionStrategy strategy)
    : NpgsqlMigrator(assembly, history, creator, generator, commands, executor, connection, sql, context,
        initializer, logger, commandLogger, provider, differ, model, options, strategy)
{
    protected override void PopulateMigrations(IEnumerable<string> appliedMigrationEntries, string? targetMigration, out MigratorData parameters)
    {
        base.PopulateMigrations(appliedMigrationEntries, targetMigration, out parameters);
        // EF commits each migration separately. Detect an irreversible Down before undoing newer identity data.
        foreach (var migration in parameters.RevertedMigrations)
        {
            _ = migration.DownOperations;
        }
    }
}
#pragma warning restore EF1001
