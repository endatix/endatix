using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

[Collection(nameof(JobsHostTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Lane", "Jobs")]
public sealed class WebHookSettingsFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const string ROUTE = "/api/tenant-settings";
    private const string STORED = """{"Events":{"FormCreated":{"IsEnabled":true,"WebHookEndpoints":[{"Url":"https://receiver.example/old?private=example","Authentication":{"Type":"ApiKey","ApiKey":"stored-secret","ApiKeyHeader":"X-Example"}}]}}}""";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Invalid_mixed_replacements_keep_settings_and_only_an_explicit_empty_map_clears_subscriptions()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        await SeedOldSettingsAsync(world);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var before = await admin.GetFromJsonAsync<JsonElement>(ROUTE, Cancellation);
        var previous = before.GetProperty("requireFolderAssignment").GetBoolean();

        // Act and assert
        string[] invalid = ["{}", """{"evnets":{}}""", """{"events":{"NoSuchEvent":{}}}""",
            STORED.Replace("X-Example", "Content-Type", StringComparison.Ordinal),
            STORED.Replace("stored-secret", "fixture-snowman-\u2603", StringComparison.Ordinal)
                .Replace("/old", "/replacement", StringComparison.Ordinal)];
        foreach (var document in invalid)
        {
            var body = new { requireFolderAssignment = !previous, webHookSettings = JsonSerializer.Deserialize<JsonElement>(document) };
            using var response = await admin.PatchAsJsonAsync(ROUTE, body, Cancellation);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var problem = await response.Content.ReadAsStringAsync(Cancellation);
            problem.Should().NotContain("fixture-snowman").And.NotContain("stored-secret").And.NotContain("receiver.example");
            var unchanged = await admin.GetFromJsonAsync<JsonElement>(ROUTE, Cancellation);
            unchanged.GetProperty("requireFolderAssignment").GetBoolean().Should().Be(previous);
            JsonElement.DeepEquals(Endpoints(before), Endpoints(unchanged)).Should().BeTrue();
        }

        using var cleared = await admin.PatchAsJsonAsync(ROUTE, new { webHookSettings = new { events = new { } } }, Cancellation);
        cleared.EnsureSuccessStatusCode();
        var after = await admin.GetFromJsonAsync<JsonElement>(ROUTE, Cancellation);
        (after.TryGetProperty("webHookSettings", out var settings) && settings.ValueKind != JsonValueKind.Null).Should().BeFalse();
    }

    [Fact]
    public async Task Manager_and_Hub_reader_get_distinct_views_of_old_and_updated_settings()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        await SeedOldSettingsAsync(world);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var reader = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);

        // Act and assert
        await AssertViewsAsync(admin, reader, "/old");
        var change = new { webHookSettings = JsonSerializer.Deserialize<JsonElement>(STORED.Replace("/old", "/new", StringComparison.Ordinal)) };
        using var updated = await admin.PatchAsJsonAsync(ROUTE, change, Cancellation);
        var body = await ReadAsync(updated);
        Endpoints(body)[0].GetProperty("url").GetString().Should().Contain("/new");
        body.GetRawText().Should().NotContain("stored-secret");
        await AssertViewsAsync(admin, reader, "/new");
        using var denied = await reader.PatchAsJsonAsync(ROUTE, change, Cancellation);
        denied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var deniedTest = await reader.PostAsJsonAsync(ROUTE + "/webhooks/test",
            new { eventName = "form_created", destinationKey = Endpoints(body)[0].GetProperty("destinationKey").GetString() }, Cancellation);
        deniedTest.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private static async Task AssertViewsAsync(HttpClient admin, HttpClient reader, string expectedPath)
    {
        using var managerResponse = await admin.GetAsync(ROUTE, Cancellation);
        var manager = await ReadAsync(managerResponse);
        Endpoints(manager)[0].GetProperty("url").GetString().Should().Contain(expectedPath);
        Endpoints(manager)[0].GetProperty("destinationKey").GetString().Should().MatchRegex("^[a-f0-9]{64}$");
        manager.GetRawText().Should().NotContain("stored-secret");
        using var readerResponse = await reader.GetAsync(ROUTE, Cancellation);
        var ordinary = await ReadAsync(readerResponse);
        Endpoints(ordinary).GetArrayLength().Should().Be(0);
        ordinary.GetRawText().Should().NotContain("receiver.example").And.NotContain("private=example").And.NotContain("stored-secret");
        ordinary.GetProperty("submissionTokenExpiryHours").ToString().Should().Be(manager.GetProperty("submissionTokenExpiryHours").ToString());
    }

    private static JsonElement Endpoints(JsonElement doc) =>
        doc.GetProperty("webHookSettings").GetProperty("events").GetProperty("FormCreated").GetProperty("webHookEndpoints");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Cancellation);

    [Theory]
    [InlineData("""{"Events":{"FormCreated":{},"formcreated":{}}}""")]
    [InlineData("""{"Events":{"FormCreated":{"WebHookEndpoints":null}}}""")]
    public async Task Unreadable_subscriptions_return_conflict_and_leave_settings_unchanged(string stored)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        await SeedOldSettingsAsync(world, stored);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        const string subscriptions = ROUTE + "/webhooks/subscriptions";

        using var list = await admin.GetAsync(subscriptions, Cancellation);
        using var add = await admin.PostAsJsonAsync(subscriptions, new { eventName = "form_created", url = "https://fixture.example/new" }, Cancellation);
        using var remove = await admin.DeleteAsync($"{subscriptions}/form_created/{new string('a', 64)}", Cancellation);

        new[] { list.StatusCode, add.StatusCode, remove.StatusCode }.Should().OnlyContain(code => code == HttpStatusCode.Conflict);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenantId = world.Tenants.Single().Id;
        var after = await db.TenantSettings.Where(row => row.TenantId == tenantId).Select(row => row.WebHookSettingsJson).SingleAsync(Cancellation);
        JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(stored), JsonSerializer.Deserialize<JsonElement>(after!)).Should().BeTrue();
    }

    private static async Task SeedOldSettingsAsync(IntegrationTestWorld world, string stored = STORED)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenantId = world.Tenants.Single().Id;
        var row = await db.TenantSettings.SingleOrDefaultAsync(s => s.TenantId == tenantId, Cancellation);
        if (row is null)
        {
            db.TenantSettings.Add(new TenantSettings(tenantId, webHookSettingsJson: stored));
        }
        else
        {
            db.Entry(row).Property(s => s.WebHookSettingsJson).CurrentValue = stored;
        }

        await db.SaveChangesAsync(Cancellation);
    }
}
