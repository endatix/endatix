using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// The form publish schema is additive: today's create and in-place save leave its new columns empty, write no draft,
/// publication or upgrade row, and keep every definition out of the unique number index.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P1")]
public sealed class FormPublishSchemaFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string FORM_JSON = """{"pages":[{"name":"page1","elements":[{"type":"text","name":"q1"}]}]}""";
    private const string EDITED_JSON = """{"pages":[{"name":"page1","elements":[{"type":"text","name":"q2"}]}]}""";

    private sealed record PublicationColumns(long? Number, long? PublishedFromDraftVersion, long? CreatedBy,
        long? RestoredFromNumber, string? ContentHash, string? PublishedJson, string? Source);

    [Fact]
    public async Task Create_and_save_leave_the_publish_columns_and_tables_empty_except_the_source()
    {
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        var formId = await CreateAndSaveFormAsync(admin);

        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var row = Assert.Single(await ReadPublicationColumnsAsync(db, formId));
        // A new form is marked as created, so the Hub can tell that it was never published.
        Assert.Equal(new PublicationColumns(null, null, null, null, null, null, null) { Source = "create" }, row);
        Assert.False(await db.FormDrafts.AnyAsync(draft => draft.FormId == formId, ct));
        Assert.False(await db.FormDraftOperations.AnyAsync(operation => operation.FormId == formId, ct));
        Assert.False(await db.FormPublications.IgnoreQueryFilters().AnyAsync(publication => publication.FormId == formId, ct));
        Assert.False(await db.Set<LegacyDraftUpgrade>().AnyAsync(upgrade => upgrade.FormId == formId, ct));
    }

    private static async Task<long> CreateAndSaveFormAsync(HttpClient admin)
    {
        var ct = TestContext.Current.CancellationToken;
        using var created = await admin.PostAsJsonAsync(
            "/api/forms", new { name = $"publish-schema-{Guid.NewGuid():N}", isEnabled = true, formDefinitionJsonData = FORM_JSON }, ct);
        created.EnsureSuccessStatusCode();
        var formId = long.Parse((await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!);
        using var saved = await admin.PatchAsJsonAsync($"/api/forms/{formId}/definition", new { jsonData = EDITED_JSON }, ct);
        saved.EnsureSuccessStatusCode();
        return formId;
    }

    private static Task<List<PublicationColumns>> ReadPublicationColumnsAsync(AppDbContext db, long formId) =>
        db.FormDefinitions.IgnoreQueryFilters().Where(row => row.FormId == formId)
            .Select(row => new PublicationColumns(row.Number, row.PublishedFromDraftVersion, row.CreatedBy,
                row.RestoredFromNumber, row.ContentHash, EF.Property<string?>(row, "PublishedJson"), row.Source))
            .ToListAsync(TestContext.Current.CancellationToken);
}
