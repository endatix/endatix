using System.Text.Json;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication.Interactions;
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
    public async Task Expanding_the_native_client_preserves_operator_permissions_old_decisions_and_logins()
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, Ct);
        using var client = world.AnonymousClient();
        var login = await LoginAsync(client, world);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var ids = db.Database.GetMigrations().ToList();
        var index = ids.FindIndex(id => id.EndsWith("_RegisterReviewedCliScopes", StringComparison.Ordinal));
        Assert.True(index > 0);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(ids[index - 1], Ct);
        login = await RotateAsync(client, login);
        var apps = db.Set<OpenIddictEntityFrameworkCoreApplication>().Where(a => a.ClientId == "endatix-cli");
        var original = JsonSerializer.Deserialize<string[]>((await apps.Select(a => a.Permissions).SingleAsync(Ct))!)!;
        var customized = original.Append("scp:unrelated-setting").ToArray();
        var stored = JsonSerializer.Serialize(customized);
        await apps.ExecuteUpdateAsync(set => set.SetProperty(a => a.Permissions, stored), Ct);
        await InsertLegacyDecisionAsync(db);
        await migrator.MigrateAsync(ids[index], Ct);
        var updated = JsonSerializer.Deserialize<string[]>((await apps.Select(a => a.Permissions).SingleAsync(Ct))!)!;
        Assert.Equal(customized.Concat(ProductPermissions()), updated);
        var legacy = await db.Set<OAuthInteraction>().AsNoTracking().SingleAsync(x => x.Id == "legacy-scope-fixture", Ct);
        Assert.Null(legacy.RequestedScopeText);
        Assert.Null(legacy.ApprovedScopeText);
        Assert.Equal("YdU1ifPgOasEaZr6nw6ED5PtWnc689CtTzvL-HIP5yc", legacy.Binding);
        Assert.Equal(["offline_access"], legacy.RequestedScopes()!.Names);
        Assert.Empty(legacy.ApprovedScopes()!.Names);
        await RotateAsync(client, login);
        await migrator.MigrateAsync(ids[index - 1], Ct);
        var reverted = JsonSerializer.Deserialize<string[]>((await apps.Select(a => a.Permissions).SingleAsync(Ct))!)!;
        Assert.Equal(customized, reverted);
    }

    private static string[] ProductPermissions() =>
        ["scp:forms:read", "scp:submissions:read", "scp:submissions:write", "scp:webhooks:read", "scp:webhooks:test", "scp:webhooks:manage"];

    private static Task InsertLegacyDecisionAsync(AppIdentityDbContext db) => db.Database.ExecuteSqlInterpolatedAsync($"""
        INSERT INTO "identity"."OAuthInteractions"
          ("Id","Nonce","Issuer","Resource","ClientId","ClientName","ExpiresAt","RenewalRequested","DeviceTokenId","UserCode",
           "Decision","RenewalApproved","UserId","TenantId","SessionId","ContextId","Completed","NextPoll","PollSeconds")
        VALUES ('legacy-scope-fixture','migration-fixture','https://issuer.example/','https://issuer.example/api','endatix-cli',
           'Endatix CLI',{DateTime.UnixEpoch},{true},'fixture-device','ABCD2345','allow',{false},1,1,{Guid.Empty},{Guid.Empty},
           {false},{DateTime.UnixEpoch},5)
        """, Ct);
}
