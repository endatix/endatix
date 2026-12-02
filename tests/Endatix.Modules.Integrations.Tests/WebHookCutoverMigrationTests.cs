using Endatix.Infrastructure.Data;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Endatix.Modules.Integrations.Tests;

public sealed class WebHookCutoverMigrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Upgrade_CreatesBindingStoreWithoutActivatingRows(bool postgres)
    {
        using IntegrationsDbContext db = postgres
            ? new IntegrationsPostgreSqlDbContext(new DbContextOptionsBuilder<IntegrationsPostgreSqlDbContext>()
                .UseNpgsql("Host=localhost").Options, DesignTimeDbContextDependencies.TenantContext)
            : new IntegrationsSqlServerDbContext(new DbContextOptionsBuilder<IntegrationsSqlServerDbContext>()
                .UseSqlServer("Server=localhost").Options, DesignTimeDbContextDependencies.TenantContext);
        var migrations = db.Database.GetMigrations().ToArray();
        var sql = db.GetService<IMigrator>().GenerateScript(migrations[0]);

        Assert.Contains("ConvertedWebHookBinding", sql, StringComparison.Ordinal);
        Assert.Contains("WebHookAuthority", sql, StringComparison.Ordinal);
        Assert.DoesNotMatch("""(?i)INSERT\s+INTO\s+\S*WebHookAuthority""", sql);
    }
}
