using Endatix.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class LoginSessionFlowTests
{
    [Fact]
    public async Task Upgrading_api_access_grants_only_the_global_creator()
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var ids = db.Database.GetMigrations().ToList();
        var target = ids.FindIndex(id => id.EndsWith("_SeedApiAccess", StringComparison.Ordinal));
        Assert.True(target > 0);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(ids[target - 1], Ct);
        Assert.False(await db.Permissions.AnyAsync(p => p.Name == "access.apps.api", Ct));
        await migrator.MigrateAsync(ids[target], Ct);
        var granted = await db.RolePermissions.Where(rp => rp.Permission.Name == "access.apps.api" && rp.IsActive)
            .Select(rp => rp.RoleId).ToListAsync(Ct);
        Assert.Equal([1439907347219611688L], granted);
    }
}
