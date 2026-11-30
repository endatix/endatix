using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Endatix.Modules.Delivery.Persistence;

internal sealed class PostgreSqlFactory : IDesignTimeDbContextFactory<DeliveryPostgreSqlDbContext>
{
    public DeliveryPostgreSqlDbContext CreateDbContext(string[] args)
    {
        var connection = DeliveryDatabase.DesignTimeConnection();
        var options = new DbContextOptionsBuilder<DeliveryPostgreSqlDbContext>().UseNpgsql(connection,
            db => db.MigrationsHistoryTable(HistoryRepository.DefaultTableName, DeliveryDbContext.Schema));
        return new(options.Options, DesignTimeDbContextDependencies.TenantContext);
    }
}

internal sealed class SqlServerFactory : IDesignTimeDbContextFactory<DeliverySqlServerDbContext>
{
    public DeliverySqlServerDbContext CreateDbContext(string[] args)
    {
        var connection = DeliveryDatabase.DesignTimeConnection();
        var options = new DbContextOptionsBuilder<DeliverySqlServerDbContext>().UseSqlServer(connection,
            db => db.MigrationsHistoryTable(HistoryRepository.DefaultTableName, DeliveryDbContext.Schema));
        return new(options.Options, DesignTimeDbContextDependencies.TenantContext);
    }
}
