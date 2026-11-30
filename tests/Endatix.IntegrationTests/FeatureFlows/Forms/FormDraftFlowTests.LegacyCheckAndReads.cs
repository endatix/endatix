using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Definition_number_cutover_preserves_a_queued_check(bool useScript)
    {
        await using var own = await OwnDatabaseWebHost.StartAsync();
        var world = await own.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor, services: own.Services);
        await SaveVersionAsync(editor, form, EDITED);
        using var scope = own.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var applied = await AppMigrationHistory.CaptureAsync(db, Cancellation);
        var (previous, target) = await NumberFormDefinitionsTests.MigrateExpansionAsync(db);
        Assert.EndsWith("_CheckOnlyFormPublications", previous);
        await applied.AssertAtAsync(previous, Cancellation);

        const long checkId = 123;
        var formId = FormId(form);
        await SeedHistoricalQueuedCheckAsync(db, formId, checkId);
        await AssertQueuedCheckAsync(db, formId, checkId);

        var migrator = db.GetService<IMigrator>();
        if (useScript)
        {
            var script = migrator.GenerateScript(previous, target, MigrationsSqlGenerationOptions.Idempotent);
            await NumberFormDefinitionsTests.ExecuteCutoverScriptAsync(db, script);
        }
        else
        {
            await migrator.MigrateAsync(target, Cancellation);
        }
        await applied.AssertAtAsync(target, Cancellation);
        await AssertQueuedCheckAsync(db, formId, checkId);
        await db.Database.MigrateAsync(Cancellation);
        await AssertQueuedCheckAsync(db, formId, checkId);
    }

    private static async Task SeedHistoricalQueuedCheckAsync(AppDbContext db, long formId, long checkId)
    {
        var now = DateTime.UtcNow;
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "FormPublications" ("Id", "FormId", "TenantId", "DraftVersion", "JsonData", "ContentHash",
                "RequestedBy_Kind", "AcknowledgedFindings", "RequestedAt", "CreatedAt", "Mode", "CheckAttempt", "Status", "IsDeleted")
            SELECT {checkId}, "FormId", "TenantId", "Version", "JsonData", "ContentHash",
                'system', '[]', {now}, {now}, 'check', 1, 'queued', {false}
            FROM "FormDrafts" WHERE "FormId" = {formId}
            """, Cancellation);
        Assert.Equal(1, inserted);
    }

    private static async Task AssertQueuedCheckAsync(AppDbContext db, long formId, long checkId)
    {
        var row = await db.FormPublications.Where(p => p.FormId == formId)
            .Select(p => new { p.Id, p.Mode, p.Status, p.CompletedAt }).SingleAsync(Cancellation);
        Assert.Equal((checkId, "check", "queued"), (row.Id, row.Mode, row.Status));
        Assert.Null(row.CompletedAt);
    }

    [Fact]
    public async Task Queued_check_allows_inline_publication_and_both_form_reads_show_its_version()
    {
        await using var own = await OwnDatabaseWebHost.StartAsync();
        var world = await own.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor, services: own.Services);
        await using var factory = new EndatixWebApplicationFactory(own.Database.ConnectionString, own.Database.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnablePublication(b, true);
            b.UseSetting("Endatix:Forms:DefinitionDeprecationUtc", "2020-01-01T00:00:00Z");
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        var check = await StartCheckAsync(client, form);
        var pending = await client.GetFromJsonAsync<JsonElement>(check, Cancellation);
        Assert.Equal("queued", pending.GetProperty("status").GetString());
        using var publish = await client.PutAsJsonAsync($"{form}/definition", new { isDraft = false, jsonData = EDITED }, Cancellation);
        publish.EnsureSuccessStatusCode();
        Assert.Equal("@1577836800", Assert.Single(publish.Headers.GetValues("Deprecation")));
        await AssertMixedWriterNumberAsync(client, form, 2);
        var detail = await client.GetFromJsonAsync<JsonElement>(form, Cancellation);
        Assert.False(detail.GetProperty("hasUnpublishedChanges").GetBoolean());
        var frozen = await client.GetFromJsonAsync<JsonElement>(check, Cancellation);
        Assert.Equal("check", frozen.GetProperty("mode").GetString());
        Assert.Equal("queued", frozen.GetProperty("status").GetString());
    }
}
