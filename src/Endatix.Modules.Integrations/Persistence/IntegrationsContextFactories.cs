using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Endatix.Modules.Integrations.Persistence;

internal sealed class PostgreSqlFactory : IDesignTimeDbContextFactory<IntegrationsPostgreSqlDbContext>
{
    public IntegrationsPostgreSqlDbContext CreateDbContext(string[] args)
    {
        var connection = ModuleDesignTimeConfiguration.GetDefaultConnectionString(ModuleDesignTimeConfiguration.Build());
        var options = new DbContextOptionsBuilder<IntegrationsPostgreSqlDbContext>().UseNpgsql(connection,
            db => db.MigrationsHistoryTable(HistoryRepository.DefaultTableName, IntegrationsDbContext.SCHEMA));
        return new(options.Options, DesignTimeDbContextDependencies.TenantContext);
    }
}

internal sealed class SqlServerFactory : IDesignTimeDbContextFactory<IntegrationsSqlServerDbContext>
{
    public IntegrationsSqlServerDbContext CreateDbContext(string[] args)
    {
        var connection = ModuleDesignTimeConfiguration.GetDefaultConnectionString(ModuleDesignTimeConfiguration.Build());
        var options = new DbContextOptionsBuilder<IntegrationsSqlServerDbContext>().UseSqlServer(connection,
            db => db.MigrationsHistoryTable(HistoryRepository.DefaultTableName, IntegrationsDbContext.SCHEMA));
        return new(options.Options, DesignTimeDbContextDependencies.TenantContext);
    }
}
