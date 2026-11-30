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
    public async Task Native_login_survives_OAuth_schema_downgrade_and_reupgrade()
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, Ct);
        using var client = world.AnonymousClient();
        var native = await LoginAsync(client, world);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var ids = db.Database.GetMigrations().ToList();
        var oauth = ids.FindIndex(id => id.EndsWith("_AddOAuthIssuer", StringComparison.Ordinal));
        Assert.True(oauth > 0);
        var migrator = db.GetService<IMigrator>();

        await migrator.MigrateAsync(ids[oauth - 1], Ct);
        Assert.DoesNotContain(ids[oauth], await db.Database.GetAppliedMigrationsAsync(Ct));
        var rotated = await RotateAsync(client, native);
        await migrator.MigrateAsync(ids[oauth], Ct);

        await RotateAsync(client, rotated);
        await LoginAsync(client, world);
        Assert.True(await db.Set<OpenIddictEntityFrameworkCoreApplication>().AnyAsync(app => app.ClientId == "endatix-cli", Ct));
    }
}
