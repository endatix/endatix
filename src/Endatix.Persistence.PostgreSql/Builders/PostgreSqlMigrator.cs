using Endatix.Persistence.PostgreSql.Migrations.AppEntities;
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
internal sealed class PostgreSqlMigrator(
    IMigrationsAssembly assembly, IHistoryRepository history, IDatabaseCreator creator,
    IMigrationsSqlGenerator generator, IRawSqlCommandBuilder commands, IMigrationCommandExecutor executor,
    IRelationalConnection connection, ISqlGenerationHelper sql, ICurrentDbContext context,
    IModelRuntimeInitializer initializer, IDiagnosticsLogger<DbLoggerCategory.Migrations> logger,
    IRelationalCommandDiagnosticsLogger commandLogger, IDatabaseProvider provider, IMigrationsModelDiffer differ,
    IDesignTimeModel model, IDbContextOptions options, IExecutionStrategy strategy)
    : NpgsqlMigrator(assembly, history, creator, generator, commands, executor, connection, sql, context,
        initializer, logger, commandLogger, provider, differ, model, options, strategy)
{
    private readonly MigrationPlanPreflight<ExtendPublicationProcessing> _preflight = new(context.Context, sql.BatchTerminator, assembly);

    protected override void PopulateMigrations(IEnumerable<string> appliedMigrationEntries, string? targetMigration, out MigratorData parameters)
    {
        base.PopulateMigrations(appliedMigrationEntries, targetMigration, out parameters);
        _preflight.Check((appliedMigrationEntries, targetMigration), parameters.AppliedMigrations, parameters.RevertedMigrations);
    }

    public override string GenerateScript(string? fromMigration = null, string? toMigration = null,
        MigrationsSqlGenerationOptions options = MigrationsSqlGenerationOptions.Default) =>
        _preflight.Script(() => base.GenerateScript(fromMigration, toMigration, options), options);
}
#pragma warning restore EF1001
