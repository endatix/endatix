using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// The rules the publish schema holds before any handler writes it: one unfinished publication per form,
/// soft-deleted publications free that slot, drafts and publications stay under their form's tenant, and an operation payload
/// round-trips through the provider's JSON column.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P1")]
public sealed class FormPublishConstraintsTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string FORM_JSON = """{"pages":[{"name":"page1","elements":[{"type":"text","name":"q1"}]}]}""";
    private const string HASH = "0000000000000000000000000000000000000000000000000000000000000000";
    private const string PAYLOAD = """{"op":"replace","path":"/pages/0/elements/0/title","value":"Größe ✓"}""";

    [Fact]
    public async Task A_second_unfinished_publication_is_refused_until_the_first_is_soft_deleted()
    {
        var (services, form) = await CreateFormAsync();

        await SaveAsync(services, Publication(form));
        var refusal = await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(services, Publication(form)));
        Assert.Contains("IX_FormPublications_Unfinished", refusal.InnerException?.Message, StringComparison.Ordinal);

        await SoftDeletePublicationsAsync(services, form.Id);
        await SaveAsync(services, Publication(form));
        Assert.Equal(1, await CountUnfinishedAsync(services, form.Id));
    }

    [Fact]
    public async Task An_operation_payload_round_trips_and_a_draft_cannot_leave_its_forms_tenant()
    {
        var (services, form) = await CreateFormAsync();

        var foreign = Create<FormDraft>(new() { ["FormId"] = form.Id, ["TenantId"] = form.TenantId + 1_000_000, ["JsonData"] = FORM_JSON, ["ContentHash"] = HASH, ["Version"] = 1L });
        await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(services, foreign));

        await SaveAsync(services, Create<FormDraft>(new() { ["FormId"] = form.Id, ["TenantId"] = form.TenantId, ["JsonData"] = FORM_JSON, ["ContentHash"] = HASH, ["Version"] = 1L }));
        await SaveAsync(services, Operation(form));

        Assert.Equal(PAYLOAD, await ReadPayloadAsync(services, form.Id));
    }

    [Fact]
    public async Task A_publication_cannot_leave_its_forms_tenant()
    {
        var (services, form) = await CreateFormAsync();
        var otherTenantId = await OtherTenantIdAsync(services, form.TenantId);

        // Both tenants exist, so only the composite key to Forms can refuse it.
        var refusal = await Assert.ThrowsAsync<DbUpdateException>(
            () => SaveAsync(services, Publication(form with { TenantId = otherTenantId })));
        Assert.Contains("FK_FormPublications_Form", refusal.InnerException?.Message, StringComparison.Ordinal);

        await SaveAsync(services, Publication(form));
        Assert.Equal(1, await CountUnfinishedAsync(services, form.Id));
    }

    [Fact]
    public async Task One_unit_of_work_saves_several_rows_that_share_the_system_actor()
    {
        var (services, form) = await CreateFormAsync();
        await SaveAsync(services, Create<FormDraft>(new() { ["FormId"] = form.Id, ["TenantId"] = form.TenantId, ["JsonData"] = FORM_JSON, ["ContentHash"] = HASH, ["Version"] = 2L }));

        // Actor.System is one shared instance: the publication and both operations hold it.
        await SaveAllAsync(services, Publication(form), Operation(form), Operation(form, version: 2));

        Assert.Equal(1, await CountUnfinishedAsync(services, form.Id));
        Assert.Equal(["system", "system"], await ReadOperationActorKindsAsync(services, form.Id));
    }

    private sealed record FormKey(long Id, long TenantId);

    private async Task<(IServiceProvider Services, FormKey Form)> CreateFormAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var world = await fixture.PrepareWorldAsync(
            IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        using var created = await admin.PostAsJsonAsync(
            "/api/forms", new { name = $"publish-constraints-{Guid.NewGuid():N}", isEnabled = true, formDefinitionJsonData = FORM_JSON }, ct);
        created.EnsureSuccessStatusCode();
        var formId = long.Parse((await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!);
        using var scope = world.Services.CreateScope();
        var tenantId = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Forms.IgnoreQueryFilters()
            .Where(row => row.Id == formId).Select(row => row.TenantId).SingleAsync(ct);
        return (world.Services, new FormKey(formId, tenantId));
    }

    private static FormPublication Publication(FormKey form) => Create<FormPublication>(new()
    {
        ["TenantId"] = form.TenantId,
        ["FormId"] = form.Id,
        ["DraftVersion"] = 1L,
        ["JsonData"] = FORM_JSON,
        ["ContentHash"] = HASH,
        ["RequestedBy"] = Actor.System,
        ["RequestedAt"] = DateTime.UtcNow,
    });

    private static FormDraftOperation Operation(FormKey form, long version = 1) => Create<FormDraftOperation>(new()
    {
        ["FormId"] = form.Id,
        ["Version"] = version,
        ["TenantId"] = form.TenantId,
        ["Kind"] = FormDraftOperationKinds.JOURNAL,
        ["Payload"] = PAYLOAD,
        ["Actor"] = Actor.System,
        ["Channel"] = "api",
        ["CreatedAt"] = DateTime.UtcNow,
    });

    // The entities have private constructors and init-only state until P2 adds their factories.
    private static T Create<T>(Dictionary<string, object> values) where T : class
    {
        var entity = (T)Activator.CreateInstance(typeof(T), nonPublic: true)!;
        foreach (var (name, value) in values)
        {
            // Declared on the type that owns the setter: TenantId and Id live on base classes.
            var declaring = typeof(T).GetProperty(name, ANY_INSTANCE)?.DeclaringType
                ?? throw new InvalidOperationException($"{typeof(T).Name} has no {name}.");
            declaring.GetProperty(name, ANY_INSTANCE)!.SetValue(entity, value);
        }

        return entity;
    }

    private const BindingFlags ANY_INSTANCE = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static async Task SaveAsync(IServiceProvider services, object entity)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Add(entity);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static async Task SaveAllAsync(IServiceProvider services, params object[] entities)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.AddRange(entities);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<string[]> ReadOperationActorKindsAsync(IServiceProvider services, long formId)
    {
        using var scope = services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().FormDraftOperations.IgnoreQueryFilters()
            .Where(row => row.FormId == formId).OrderBy(row => row.Version).Select(row => row.Actor.Kind)
            .ToArrayAsync(TestContext.Current.CancellationToken);
    }

    private static async Task SoftDeletePublicationsAsync(IServiceProvider services, long formId)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (var publication in await db.FormPublications.IgnoreQueryFilters()
                     .Where(row => row.FormId == formId).ToListAsync(TestContext.Current.CancellationToken))
        {
            publication.Delete();
        }

        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<long> OtherTenantIdAsync(IServiceProvider services, long tenantId)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var otherTenantId = await db.Set<Tenant>().IgnoreQueryFilters().Where(row => row.Id != tenantId)
            .Select(row => row.Id).FirstOrDefaultAsync(TestContext.Current.CancellationToken);
        if (otherTenantId == 0)
        {
            var suffix = Guid.NewGuid().ToString("N")[..8];
            db.Add(new Tenant($"publish-constraints-{suffix}", suffix));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            otherTenantId = await db.Set<Tenant>().IgnoreQueryFilters().Where(row => row.Id != tenantId)
                .Select(row => row.Id).FirstAsync(TestContext.Current.CancellationToken);
        }

        return otherTenantId;
    }

    private static async Task<int> CountUnfinishedAsync(IServiceProvider services, long formId)
    {
        using var scope = services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().FormPublications.IgnoreQueryFilters()
            .CountAsync(row => row.FormId == formId && !row.IsDeleted && row.CompletedAt == null, TestContext.Current.CancellationToken);
    }

    private static async Task<string> ReadPayloadAsync(IServiceProvider services, long formId)
    {
        using var scope = services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().FormDraftOperations.IgnoreQueryFilters()
            .Where(row => row.FormId == formId).Select(row => row.Payload).SingleAsync(TestContext.Current.CancellationToken);
    }
}
