using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
public sealed partial class CheckOnlyMigrationTests
{
    [Fact]
    public async Task CheckOnly_upgrade_preserves_old_publications_and_ungrouped_reports()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var id = await CreateFormAsync(host, ct);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var previous = db.Database.GetMigrations().Single(m => m.EndsWith("_AddFormPublications", StringComparison.Ordinal));
        await db.GetService<IMigrator>().MigrateAsync(previous, ct);
        await InsertPreviousRowAsync(db, id, ct);

        await db.Database.MigrateAsync(ct);

        var historical = (await db.FormPublications.SingleAsync(p => p.FormId == id, ct)).View();
        Assert.Equal("publish", historical.Mode);
        Assert.Null(historical.BaselineToken);
        Assert.Equal("refused", historical.Status);
        var finding = Assert.Single(historical.Findings!.Findings);
        Assert.Null(finding.Group);
        Assert.Equal("old-key", finding.Key);
        await AssertCannotCommitCheckAsync(db, ct);
    }

    [Theory]
    [InlineData("checked")]
    [InlineData("refused")]
    [InlineData("publish")]
    public async Task CheckOnly_downgrade_preserves_terminal_checks_and_allows_publish_only_history(string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var form = await CreateFormAsync(host, ct);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await NumberFormDefinitionsTests.MigrateExpansionAsync(db);
        await InsertPreviousRowAsync(db, form, ct);
        var previous = db.Database.GetMigrations().Single(m => m.EndsWith("_AddFormPublications", StringComparison.Ordinal));
        var migrator = db.GetService<IMigrator>();
        var history = await db.Database.GetAppliedMigrationsAsync(ct);
        if (operation == "publish")
        {
            await migrator.MigrateAsync(previous, ct);
            await AssertHistoryAtAsync(db, (previous, history), ct);
            await db.Database.MigrateAsync(ct);
            var publish = await db.FormPublications.SingleAsync(ct);
            Assert.Equal(123, publish.Id);
            Assert.Equal("publish", publish.Mode);
            Assert.Equal("refused", publish.Status);
            return;
        }
        var token = new string('b', 64);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "FormPublications" SET "Mode"='check',"Status"={operation},"CheckAttempt"=2,"BaselineToken"={token} WHERE "Id"=123
            """, ct);

        var error = await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => migrator.MigrateAsync(previous, ct));
        Assert.Contains("check operations", error.Message);
        Assert.Equal(history, await db.Database.GetAppliedMigrationsAsync(ct));
        var row = await db.FormPublications.Select(p => new { p.Id, p.Mode, p.Status, p.CheckAttempt, p.BaselineToken, p.CompletedAt, p.FindingsJson })
            .SingleAsync(ct);
        Assert.Equal((123L, "check", operation, 2L, token), (row.Id, row.Mode, row.Status, row.CheckAttempt, row.BaselineToken));
        Assert.NotNull(row.CompletedAt);
        Assert.Equal("old-key", Assert.Single(JsonSerializer.Deserialize<FormCheckReport>(row.FindingsJson!)!.Findings).Key);
        await AssertCannotCommitCheckAsync(db, ct);
    }

    private static async Task AssertHistoryAtAsync(AppDbContext db, (string Target, IEnumerable<string> Before) expectedState, CancellationToken ct)
    {
        var app = db.Database.GetMigrations().ToArray();
        Assert.Contains(expectedState.Target, app);
        var unrelated = expectedState.Before.Except(app);
        var expected = unrelated.Concat(app.TakeWhile(id => id != expectedState.Target)).Append(expectedState.Target);
        Assert.Equal(expected.Order(StringComparer.Ordinal), await db.Database.GetAppliedMigrationsAsync(ct));
    }

    private static async Task<long> CreateFormAsync(OwnDatabaseWebHost host, CancellationToken ct)
    {
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: ct);
        using var created = await admin.PostAsJsonAsync("/api/forms", new { name = "Upgrade", isEnabled = true, formDefinitionJsonData = "{}" }, ct);
        created.EnsureSuccessStatusCode();
        return long.Parse((await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!);
    }

    private static async Task AssertCannotCommitCheckAsync(AppDbContext db, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE "FormPublications" SET "Mode"='check', "Status"='checking', "CompletedAt"=NULL WHERE "Id"=123
            """, ct);
        var error = await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => db.Database.ExecuteSqlRawAsync("""
            UPDATE "FormPublications" SET "Status"='committing' WHERE "Id"=123
            """, ct));
        Assert.Contains("CK_FormPublications_CheckStage", error.Message);
    }

    private static Task InsertPreviousRowAsync(AppDbContext db, long formId, CancellationToken ct)
    {
        const string report = """
            {"DraftVersion":"0","ContentHash":"old","Outcome":"warn","Findings":[{"Key":"old-key","Code":"old",
            "Severity":"warning","Blocking":false,"RequiresAck":true,"Message":"Review","Path":{}}]}
            """;
        var now = DateTime.UtcNow;
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "FormPublications" ("Id","FormId","TenantId","DraftVersion","JsonData","ContentHash","RequestedBy_Kind",
                "AcknowledgedFindings","RequestedAt","CompletedAt","CreatedAt","Status","FindingsJson","IsDeleted")
            SELECT 123,"Id","TenantId",0,{"{}"},'old','user','[]',{now},{now},{now},'refused',{report},{false}
            FROM "Forms" WHERE "Id"={formId}
            """, ct);
    }
}
