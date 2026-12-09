using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions.Authorization;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;

namespace Endatix.IntegrationTests;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
public sealed class WebHookEndpointManagementTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string TENANT_PATH = "/api/tenant-settings/webhook-endpoints";
    private static readonly string[] _events = ["form_created"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Delegated_settings_manager_can_manage_tenant_destinations()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        var tenantId = world.Tenants.Single().Id;
        const string role = "Destination manager";
        const string account = "manager@example.invalid";
        var seed = new IntegrationSeedBuilder(world.Services);
        await seed.SeedRoleAsync(tenantId, role, Ct);
        await seed.SeedRolePermissionsAsync(tenantId, role, [Actions.Tenant.ManageSettings], Ct);
        await seed.SeedUserAsync(tenantId, account, account, cancellationToken: Ct);
        await seed.SeedUserRoleAssignmentAsync(tenantId, account, role, Ct);
        using var manager = await world.AsAsync(TestPersona.CustomRole(role), userName: account,
            mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        await using var root = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = root.WithWebHostBuilder(b => b.UseSetting("Endatix:FeatureFlags:IntegrationsModule", "true"));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = manager.DefaultRequestHeaders.Authorization;
        await ManageAsync(client, TENANT_PATH);
    }

    [Fact]
    public async Task Form_editor_manages_only_destinations_in_the_owned_form_scope()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var form = await admin.PostAsJsonAsync("/api/forms", new
        {
            name = "Notifications",
            isEnabled = true,
            formDefinitionSchema = new { pages = Array.Empty<object>() }
        }, Ct);
        var formId = (await form.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString();
        var collection = $"/api/forms/{formId}/webhook-endpoints";
        await using var root = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = root.WithWebHostBuilder(b => b.UseSetting("Endatix:FeatureFlags:IntegrationsModule", "true"));
        using var client = host.CreateClient();
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await ManageAsync(client, collection);
        using var other = await world.AsAsync(TestPersona.TenantAdmin, tenantIndex: 1, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        client.DefaultRequestHeaders.Authorization = other.DefaultRequestHeaders.Authorization;
        using var missing = await client.GetAsync(collection, Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Tenant_admin_manages_destinations_only_when_routes_are_enabled()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        await using (var off = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider)
            .WithWebHostBuilder(b => b.UseSetting("Endatix:FeatureFlags:IntegrationsModule", "false")))
        {
            using var darkClient = off.CreateClient();
            darkClient.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
            using var dark = await darkClient.GetAsync(TENANT_PATH, Ct);
            Assert.Equal(HttpStatusCode.NotFound, dark.StatusCode);
        }

        await using var root = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = root.WithWebHostBuilder(b => b.UseSetting("Endatix:FeatureFlags:IntegrationsModule", "true"));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        var id = await ManageAsync(client, TENANT_PATH);

        using var creator = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        client.DefaultRequestHeaders.Authorization = creator.DefaultRequestHeaders.Authorization;
        using var hidden = await client.GetAsync(TENANT_PATH, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, hidden.StatusCode);
        using var missing = await client.GetAsync($"/api/forms/{id}/webhook-endpoints", Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    private static async Task<string> ManageAsync(HttpClient client, string collection)
    {
        var create = await client.PostAsJsonAsync(collection, new { url = "https://example.org/create", events = _events }, Ct);
        using var created = create;
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var receipt = await created.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var id = receipt.GetProperty("endpoint").GetProperty("id").ToString();
        var row = $"{collection}/{id}";
        var listing = await client.GetFromJsonAsync<JsonElement>(collection, Ct);
        Assert.False(listing.GetProperty("items")[0].TryGetProperty("signingSecret", out _));
        Assert.False(listing.GetRawText().Contains(receipt.GetProperty("signingSecret").GetString()!, StringComparison.Ordinal));
        await ChangeAsync(client, row + "/rotate", 1);
        await ChangeAsync(client, row + "/disable", 2);
        await ChangeAsync(client, row + "/enable", 3);
        client.DefaultRequestHeaders.IfMatch.ParseAdd("\"4\"");
        using var deleted = await client.DeleteAsync(row, Ct);
        deleted.EnsureSuccessStatusCode();
        return id;
    }

    private static async Task ChangeAsync(HttpClient client, string path, int version)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.IfMatch.ParseAdd($"\"{version}\"");
        using var response = await client.SendAsync(request, Ct);
        response.EnsureSuccessStatusCode();
    }
}
