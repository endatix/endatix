using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class NumberFormDefinitionsTests
{
    private const string EXACT_SURVEY = """{"n":1e+02,"pages":[{"elements":[{"name":"published_amount","type":"text"}]}]}""";
    // SHA-256 of the canonical UTF-8 text above, including the numeric token's spelling.
    private const string EXACT_HASH = "cd70a140a03793978e9cb1659a64d368ab2203bdb3150753e2463ae31c69aa83";

    [Fact]
    public async Task Reloaded_publication_remains_clean_and_discard_restores_its_exact_text_and_hash()
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        var id = await PreviouslyPublishedForm.SeedAsync(host.Services, admin, "{}");
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (definition, revision) = await PublishExactAsync(db, id);
        var route = $"/api/forms/{id}/draft";
        var baseline = await admin.GetFromJsonAsync<JsonElement>(route, Ct);
        AssertExactDraft(baseline, 0);
        admin.DefaultRequestHeaders.Add("If-Draft-Baseline", baseline.GetProperty("baselineToken").GetString());
        admin.DefaultRequestHeaders.IfMatch.ParseAdd("\"0\"");
        using var unchanged = await admin.PutAsJsonAsync(route, new { jsonData = EXACT_SURVEY }, Ct);
        AssertExactDraft(await unchanged.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Ct), 0);

        using var edit = await admin.PutAsJsonAsync(route, new { jsonData = """{"title":"Edited"}""" }, Ct);
        edit.EnsureSuccessStatusCode();
        admin.DefaultRequestHeaders.IfMatch.Clear();
        admin.DefaultRequestHeaders.IfMatch.Add(edit.Headers.ETag!);
        using var discard = await admin.DeleteAsync(route, Ct);
        AssertExactDraft(await discard.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Ct), 3);
        admin.DefaultRequestHeaders.IfMatch.Clear();
        AssertExactDraft(await admin.GetFromJsonAsync<JsonElement>(route, Ct), 3);
        var snapshot = await db.FormDraftOperations.AsNoTracking().SingleAsync(r => r.FormId == id && r.Reason == "discard", Ct);
        snapshot.Payload.Should().Be(EXACT_SURVEY);
        snapshot.ContentHash.Should().Be(EXACT_HASH);
        var published = await db.FormDefinitions.AsNoTracking().SingleAsync(d => d.Id == definition, Ct);
        published.JsonData.Should().Be(EXACT_SURVEY);
        published.ContentHash.Should().Be(EXACT_HASH);
        await AssertCompiledAsync(host, await AssertCompileEventAsync(db, id, revision), published);
    }

    [Fact]
    public async Task Targeted_finisher_seeds_the_adoption_tape_from_exact_published_text()
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        var id = await PreviouslyPublishedForm.SeedAsync(host.Services, admin, "{}");
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (definition, _) = await PublishExactAsync(db, id);
        var numbering = db.Database.GetMigrations().Single(m => m.EndsWith("_NumberFormDefinitions", StringComparison.Ordinal));
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(numbering, Ct);
        await InsertOldShapeAsync(db, definition, 103);
        db.Set<LegacyDraftUpgrade>().Add(new(id, 103));
        await db.SaveChangesAsync(Ct);

        await migrator.MigrateAsync(numbering, Ct);
        await migrator.MigrateAsync(numbering, Ct);

        var rows = await db.FormDraftOperations.AsNoTracking().Where(r => r.FormId == id).OrderBy(r => r.Version).ToListAsync(Ct);
        rows.Select(r => r.Reason).Should().Equal("seed", "adopt");
        rows[0].Payload.Should().Be(EXACT_SURVEY);
        rows[0].ContentHash.Should().Be(EXACT_HASH);
        var head = await db.FormDrafts.AsNoTracking().SingleAsync(d => d.FormId == id, Ct);
        head.JsonData.Should().Be(rows[1].Payload);
        head.ContentHash.Should().Be(rows[1].ContentHash);
    }

    private static async Task<(long Definition, long Revision)> PublishExactAsync(AppDbContext db, long id)
    {
        var form = await db.Forms.SingleAsync(f => f.Id == id, Ct);
        var published = FormDefinition.FromDraft(form, new(2, 0, EXACT_SURVEY, EXACT_HASH), new(DateTime.UnixEpoch, null));
        form.Publish(published, "Exact numeric token");
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        // Make the two representations observably different on either provider, even if its native JSON preserves spelling.
        var native = EXACT_SURVEY.Replace("1e+02", "100", StringComparison.Ordinal);
        (await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "FormDefinitions" SET "JsonData" = CAST({native} AS json) WHERE "Id" = {published.Id}
            """, Ct)).Should().Be(1);
        return (published.Id, form.Revision);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Finisher_adopts_a_stray_without_a_live_pointer_but_preserves_a_more_recent_live_edit(bool hasLiveEdit)
    {
        await using var host = await OwnDatabaseWebHost.StartAsync();
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        var id = await PreviouslyPublishedForm.SeedAsync(host.Services, admin, "{}");
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var active = await db.Forms.Where(f => f.Id == id).Select(f => f.ActiveDefinitionId!.Value).SingleAsync(Ct);
        var numbering = db.Database.GetMigrations().Single(m => m.EndsWith("_NumberFormDefinitions", StringComparison.Ordinal));
        await db.GetService<IMigrator>().MigrateAsync(numbering, Ct);
        await InsertOldShapeAsync(db, active, 103); // Stray created one day after the epoch.
        if (hasLiveEdit)
        {
            await db.FormDefinitions.Where(d => d.Id == active).ExecuteUpdateAsync(set =>
                set.SetProperty(d => d.CreatedAt, DateTime.UnixEpoch).SetProperty(d => d.ModifiedAt, DateTime.UnixEpoch.AddDays(2)), Ct);
        }
        else
        {
            await db.Forms.Where(f => f.Id == id).ExecuteUpdateAsync(set => set.SetProperty(f => f.ActiveDefinitionId, (long?)null), Ct);
        }
        db.Set<LegacyDraftUpgrade>().Add(new(id, 103));
        await db.SaveChangesAsync(Ct);

        await db.GetService<IMigrator>().MigrateAsync(numbering, Ct);

        var tape = await db.FormDraftOperations.Where(r => r.FormId == id).OrderBy(r => r.Version).ToListAsync(Ct);
        if (hasLiveEdit)
        {
            tape.Should().BeEmpty();
            (await db.FormDrafts.AnyAsync(d => d.FormId == id, Ct)).Should().BeFalse();
        }
        else
        {
            tape.Select(r => r.Reason).Should().Equal("seed", "adopt");
            tape[0].Payload.Should().Be(FormDefinitionDefaults.Json);
            JsonSerializer.Deserialize<JsonElement>(tape[1].Payload).GetProperty("z").GetInt32().Should().Be(2);
        }
        (await db.Set<LegacyDraftUpgrade>().AnyAsync(r => r.FormId == id, Ct)).Should().BeFalse();
    }

    private static void AssertExactDraft(JsonElement body, long version)
    {
        // Version numbers may be encoded as strings on the HTTP boundary.
        body.GetProperty("version").ToString().Should().Be(version.ToString(System.Globalization.CultureInfo.InvariantCulture));
        body.GetProperty("jsonData").GetString().Should().Be(EXACT_SURVEY);
        body.GetProperty("contentHash").GetString().Should().Be(EXACT_HASH);
        body.GetProperty("hasUnpublishedChanges").GetBoolean().Should().BeFalse();
    }
}
