using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Integrations;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ImportedEndpoint = Endatix.Modules.Integrations.WebHookEndpoint;

namespace Endatix.IntegrationTests;

public sealed partial class WebHookEndpointReconciliationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replacement_between_scans_has_its_own_key_identity_and_history(bool formSettings)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var scope = world.Services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = await SeedOwnerAsync(app, world.Tenants.Single().Id, formSettings);
        var imported = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var entries = imported.Endpoints.AsNoTracking().Where(e => e.TenantId == owner.TenantId && e.FormId == owner.FormId);
        var reconcile = scope.ServiceProvider.GetRequiredService<EndpointOwnerReconciliation>();
        Assert.True(await reconcile.ReconcileAsync(owner, Ct));
        var first = await entries.SingleAsync(Ct);
        var originalGeneration = Assert.IsType<Guid>(first.LegacyGeneration);
        Assert.NotEqual(Guid.Empty, originalGeneration);
        var attempt = await SeedHistoryAsync(app, owner, originalGeneration);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        Assert.Equal(1, await HistoryCountAsync(admin, owner));
        await SetOwnerSettingsAsync(app, owner, Settings(BEFORE));
        Assert.True(await reconcile.ReconcileAsync(owner, Ct));
        AssertUnchanged(first, await entries.SingleAsync(Ct));

        await SetOwnerSettingsAsync(app, owner, new());
        await SetOwnerSettingsAsync(app, owner, Settings(BEFORE));
        Assert.True(await reconcile.ReconcileAsync(owner, Ct));

        var replacement = await entries.SingleAsync(Ct);
        AssertFresh(first, replacement, scope.ServiceProvider.GetRequiredService<ISecretProtector>());
        var retired = await imported.Endpoints.IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete]).SingleAsync(e => e.Id == first.Id, Ct);
        Assert.NotNull(retired.DeletedAt);
        Assert.True(retired.SigningSecretCiphertext == first.SigningSecretCiphertext);
        Assert.Equal(originalGeneration, (await app.WebHookAttempts.AsNoTracking().SingleAsync(e => e.Id == attempt, Ct)).Generation);
        Assert.Equal(0, await HistoryCountAsync(admin, owner));
        Assert.True(await reconcile.ReconcileAsync(owner, Ct));
        AssertUnchanged(replacement, await entries.SingleAsync(Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Zero_source_generation_is_valid_but_a_null_projection_cannot_establish_continuity(bool formSettings)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var scope = world.Services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = await SeedOwnerAsync(app, world.Tenants.Single().Id, formSettings);
        await SetSigningStateAsync(app, owner, Guid.Empty);
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var entries = db.Endpoints.AsNoTracking().Where(e => e.TenantId == owner.TenantId && e.FormId == owner.FormId);
        var reconcile = scope.ServiceProvider.GetRequiredService<EndpointOwnerReconciliation>();
        Assert.True(await reconcile.ReconcileAsync(owner, Ct));
        var first = await entries.SingleAsync(Ct);
        Assert.Equal(Guid.Empty, first.LegacyGeneration);
        Assert.True(await reconcile.ReconcileAsync(owner, Ct));
        AssertUnchanged(first, await entries.SingleAsync(Ct));

        await entries.ExecuteUpdateAsync(update => update.SetProperty(e => e.LegacyGeneration, (Guid?)null), Ct);
        Assert.True(await reconcile.ReconcileAsync(owner, Ct));

        var replacement = await entries.SingleAsync(Ct);
        Assert.NotEqual(first.Id, replacement.Id);
        Assert.Equal(Guid.Empty, replacement.LegacyGeneration);
        await SetSigningStateAsync(app, owner, Guid.NewGuid());
        Assert.False(await reconcile.ReconcileAsync(owner, Ct));
        AssertUnchanged(replacement, await entries.SingleAsync(Ct));
    }

    private static void AssertUnchanged(ImportedEndpoint expected, ImportedEndpoint actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.Version, actual.Version);
        Assert.Equal(expected.LegacyGeneration, actual.LegacyGeneration);
        Assert.True(expected.SigningSecretCiphertext == actual.SigningSecretCiphertext);
    }

    private static void AssertFresh(ImportedEndpoint original, ImportedEndpoint replacement, ISecretProtector secrets)
    {
        Assert.NotEqual(original.Id, replacement.Id);
        Assert.NotNull(replacement.LegacyGeneration);
        Assert.NotEqual(original.LegacyGeneration, replacement.LegacyGeneration);
        Assert.Null(replacement.PreviousSigningSecretCiphertext);
        var originalKey = original.SigningSecrets(secrets, DateTimeOffset.UtcNow).Single();
        var replacementKey = replacement.SigningSecrets(secrets, DateTimeOffset.UtcNow).Single();
        Assert.False(string.Equals(originalKey, replacementKey, StringComparison.Ordinal));
    }

    private static async Task<long> SeedHistoryAsync(AppDbContext db, EndpointOwner owner, Guid generation)
    {
        var target = new WebHookDestination(new(owner.TenantId, "form_created", owner.FormId), owner.FormId,
            WebHookDestinations.Key(BEFORE), generation);
        var row = WebHookAttemptRow.From(new(target, 42), new(DateTimeOffset.UtcNow, 1, "delivered", 204, "unsigned"));
        db.WebHookAttempts.Add(row);
        await db.SaveChangesAsync(Ct);
        return row.Id;
    }

    private static async Task<int> HistoryCountAsync(HttpClient admin, EndpointOwner owner)
    {
        var path = owner.FormId.HasValue ? $"/api/forms/{owner.FormId}" : "/api/tenant-settings";
        var history = await admin.GetFromJsonAsync<JsonElement>($"{path}/webhooks/{WebHookDestinations.Key(BEFORE)}/deliveries", Ct);
        return history.GetProperty("items").GetArrayLength();
    }

    private static async Task SetOwnerSettingsAsync(AppDbContext db, EndpointOwner owner, WebHookConfiguration settings)
    {
        if (owner.FormId is { } id)
        {
            (await db.Forms.SingleAsync(f => f.Id == id, Ct)).UpdateWebHookSettings(settings);
        }
        else
        {
            (await db.TenantSettings.SingleAsync(t => t.TenantId == owner.TenantId, Ct)).UpdateWebHookSettings(settings);
        }
        await db.SaveChangesAsync(Ct);
    }

    private static Task<int> SetSigningStateAsync(AppDbContext db, EndpointOwner owner, Guid version) => owner.FormId is { } id
        ? db.Forms.Where(f => f.Id == id).ExecuteUpdateAsync(u => u.SetProperty(f => f.WebHookVersion, version)
            .SetProperty(f => f.WebHookSigningJson, "{}"), Ct)
        : db.TenantSettings.Where(t => t.TenantId == owner.TenantId).ExecuteUpdateAsync(u => u.SetProperty(t => t.WebHookVersion, version)
            .SetProperty(t => t.WebHookSigningJson, "{}"), Ct);
}
