using System.Net;
using System.Net.Http.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Integrations;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
public sealed class WebHookEndpointConfigurationTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string ORIGINAL = "https://receiver.invalid/Forms";
    private const string CHANGED = "https://receiver.invalid/forms";
    private static readonly string[] _events = ["form_created"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Imported_configuration_rejects_conflicting_management_while_the_old_writer_is_active()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var root = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = root.WithWebHostBuilder(b => b.UseSetting("Endatix:FeatureFlags:IntegrationsModule", "true"));
        using var auth = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = auth.DefaultRequestHeaders.Authorization;
        await using var scope = host.Services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenant = world.Tenants.Single().Id;
        var enrollment = await SeedEnrollmentAsync(app, tenant);
        var owner = app.TenantSettings.Where(t => t.TenantId == tenant).AsNoTracking();
        var old = await owner.SingleAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<EndpointBackfill>().RunAsync(Ct);
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var rows = db.Endpoints.AsNoTracking().Where(e => e.TenantId == tenant && e.Url == ORIGINAL);
        var row = await rows.SingleAsync(Ct);
        var path = $"/api/tenant-settings/webhook-endpoints/{row.Id}";

        await AssertConflictsAsync(client, path);

        var saved = await rows.SingleAsync(Ct);
        Assert.True(saved.IsEnabled);
        Assert.Equal(row.Version, saved.Version);
        Assert.Equal(row.EventTypesJson, saved.EventTypesJson);
        Assert.True(saved.CustomHeadersCiphertext == row.CustomHeadersCiphertext);
        var current = await owner.SingleAsync(Ct);
        Assert.Equal(old.WebHookVersion, current.WebHookVersion);
        Assert.True(old.WebHookSettingsJson == current.WebHookSettingsJson);
        Assert.True(enrollment == current.WebHookSigningJson);
        using var renamed = await EditAsync(client, path, new { url = ORIGINAL, events = _events, name = "Local name" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
    }

    private static async Task AssertConflictsAsync(HttpClient client, string path)
    {
        using var move = await EditAsync(client, path, new { url = CHANGED, events = _events, customHeaders = new { } });
        using var membership = await EditAsync(client, path, new { url = ORIGINAL, events = new List<string> { "form_deleted" } });
        using var fields = await EditAsync(client, path, new { url = ORIGINAL, events = _events, customHeaders = new { Example = "fixture" } });
        Assert.All(new[] { move, membership, fields }, response => Assert.Equal(HttpStatusCode.Conflict, response.StatusCode));
        foreach (var (method, url) in new[] { (HttpMethod.Post, path + "/disable"), (HttpMethod.Delete, path) })
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.IfMatch.ParseAdd("\"1\"");
            using var response = await client.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }
    }

    [Fact]
    public async Task Editing_a_row_owned_destination_commits_only_an_explicit_receiver_change()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var root = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = root.WithWebHostBuilder(b => b.UseSetting("Endatix:FeatureFlags:IntegrationsModule", "true"));
        using var auth = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = auth.DefaultRequestHeaders.Authorization;
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        var headers = scope.ServiceProvider.GetRequiredService<EndpointHeaders>();
        var row = await SeedAsync(db, headers, world.Tenants.Single().Id);
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var enrollment = await SeedEnrollmentAsync(app, row.TenantId);
        var path = $"/api/tenant-settings/webhook-endpoints/{row.Id}";

        using var rejected = await EditAsync(client, path, new { url = CHANGED, events = _events, name = "Different" });

        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var saved = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == row.Id, Ct);
        Assert.Equal(ORIGINAL, saved.Url);
        Assert.Equal(row.Version, saved.Version);
        Assert.Equal(row.ModifiedAt, saved.ModifiedAt);
        Assert.Equal(row.Name, saved.Name);
        Assert.Equal(row.EventTypesJson, saved.EventTypesJson);
        Assert.True(row.CustomHeadersCiphertext == saved.CustomHeadersCiphertext);

        using var cleared = await EditAsync(client, path, new { url = CHANGED, events = _events, customHeaders = new { } });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        var moved = await db.Endpoints.AsNoTracking().SingleAsync(e => e.Id == row.Id, Ct);
        Assert.Equal(CHANGED, moved.Url);
        Assert.Equal(row.Version + 1, moved.Version);
        Assert.False(headers.HasCredentials(moved.TenantId, moved.CustomHeadersCiphertext));
        var owner = await app.TenantSettings.AsNoTracking().SingleAsync(e => e.TenantId == row.TenantId, Ct);
        Assert.True(owner.WebHookSigningJson == enrollment);
        Assert.True(owner.WebHookSigning.Find(WebHookDestinations.Key(ORIGINAL))?.RequiresSigning);
        Assert.Null(owner.WebHookSigning.Find(WebHookDestinations.Key(CHANGED)));
    }

    private static async Task<string> SeedEnrollmentAsync(AppDbContext app, long tenantId)
    {
        var owner = await app.TenantSettings.SingleOrDefaultAsync(t => t.TenantId == tenantId, Ct);
        if (owner is null)
        {
            owner = new TenantSettings(tenantId);
            app.TenantSettings.Add(owner);
        }
        var settings = new WebHookConfiguration();
        settings.Events["FormCreated"] = new() { IsEnabled = true, WebHookEndpoints = [new() { Url = ORIGINAL }] };
        owner.UpdateWebHookSettings(settings);
        owner.UpdateWebHookSigning(WebHookDestinations.Key(ORIGINAL), "synthetic-protected-marker", DateTimeOffset.UtcNow);
        await app.SaveChangesAsync(Ct);
        return owner.WebHookSigningJson;
    }

    private static async Task<WebHookEndpoint> SeedAsync(IntegrationsDbContext db, EndpointHeaders headers, long tenant)
    {
        var row = new WebHookEndpoint(tenant, null, ORIGINAL);
        row.Initialize(null, DateTimeOffset.UtcNow);
        row.Configure("Original", ["form_created", "form_updated"], headers.Protect(tenant, new()
        {
            ["form_created"] = [],
            ["form_updated"] = new() { ["X-Fixture"] = "synthetic-original" }
        }));
        db.Endpoints.Add(row);
        await db.SaveChangesAsync(Ct);
        return row;
    }

    private static async Task<HttpResponseMessage> EditAsync(HttpClient client, string path, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(body) };
        request.Headers.IfMatch.ParseAdd("\"1\"");
        return await client.SendAsync(request, Ct);
    }
}
