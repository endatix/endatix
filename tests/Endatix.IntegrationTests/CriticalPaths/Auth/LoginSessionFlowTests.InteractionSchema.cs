using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.EntityFrameworkCore.Models;

namespace Endatix.IntegrationTests;

public sealed partial class LoginSessionFlowTests
{
    [Fact]
    public async Task Interaction_migration_upgrades_the_existing_native_client_registration_without_replacing_logins()
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, Ct);
        using var client = world.AnonymousClient();
        var session = await LoginAsync(client, world);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var ids = db.Database.GetMigrations().ToList();
        var target = ids.FindIndex(id => id.EndsWith("_AddOAuthInteractions", StringComparison.Ordinal));
        Assert.True(target > 0);
        var migrator = db.GetService<IMigrator>();
        var permissions = db.Set<OpenIddictEntityFrameworkCoreApplication>().Where(app => app.ClientId == "endatix-cli")
            .Select(app => app.Permissions);
        await migrator.MigrateAsync(ids[target - 1], Ct);
        Assert.DoesNotContain("ept:device_authorization", await permissions.SingleAsync(Ct));
        session = await RotateAsync(client, session);
        await migrator.MigrateAsync(ids[target], Ct);
        Assert.Contains("ept:device_authorization", await permissions.SingleAsync(Ct));
        await RotateAsync(client, session);
    }
}
