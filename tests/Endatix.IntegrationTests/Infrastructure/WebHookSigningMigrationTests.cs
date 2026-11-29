using System.Text.Json.Nodes;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

[Collection(nameof(DbIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
public sealed class WebHookSigningMigrationTests(DbIntegrationFixture fixture)
{
    private const long TENANT = 91;
    private const long FORM = 191;
    private const string SETTINGS = """{"Events":{"FormCreated":{"IsEnabled":true,"WebHookEndpoints":[{"Url":"https://receiver.example/fixture"}]}}}""";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Upgrade_preserves_destination_settings_without_enrolling_them_or_guessing_historical_signatures()
    {
        await fixture.Checkpoint.ResetAsync(fixture.ConnectionString, fixture.Provider, Ct);
        using var services = (ServiceProvider)IntegrationCoreMigrationTestHelper.BuildServiceProvider(fixture.ConnectionString, fixture.Provider);
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ids = db.Database.GetMigrations().ToList();
        var signing = ids.FindIndex(id => id.EndsWith("_WebHookDeliverySigning", StringComparison.Ordinal));
        signing.Should().BePositive();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(ids[signing - 1], Ct);
        var writer = new HistoricalWebHookRows(db, TENANT);
        await writer.InsertTenantAsync();
        await writer.InsertSettingsAsync(SETTINGS);
        await writer.InsertFormAsync(FORM, "existing destination", SETTINGS);

        await migrator.MigrateAsync(ids[signing], Ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "WebHookAttempts" ("Id","TenantId","OwnerFormId","DestinationKey","Generation","HookId","EventName","Started","LatencyMs","Outcome","StatusCode")
            VALUES (101,{TENANT},{FORM},'fixture',{Guid.Empty},123,'form_created',{DateTimeOffset.UnixEpoch},1,'delivered',202)
            """, Ct);
        await db.Database.MigrateAsync(Ct);

        var form = await db.Forms.SingleAsync(f => f.Id == FORM, Ct);
        var tenant = await db.TenantSettings.SingleAsync(t => t.TenantId == TENANT, Ct);
        AssertLegacyOwner(form, form.WebHookSettingsJson!);
        AssertLegacyOwner(tenant, tenant.WebHookSettingsJson!);
        (await db.WebHookAttempts.SingleAsync(r => r.Id == 101, Ct)).SigningState.Should().Be("unknown");
    }

    private static void AssertLegacyOwner(IWebHookOwner owner, string document)
    {
        owner.WebHookVersion.Should().Be(Guid.Empty);
        owner.WebHookSigning.Should().BeEmpty();
        JsonNode.DeepEquals(JsonNode.Parse(document), JsonNode.Parse(SETTINGS)).Should().BeTrue();
    }
}
