using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;
using StandardWebhooks;

namespace Endatix.IntegrationTests;

public sealed partial class WebHookUpgradeTests
{
    private static readonly string[] _created = ["form_created"];
    private static readonly string[] _createdAndUpdated = ["form_created", "form_updated"];
    [Fact]
    public async Task MarkedRoutes_ConditionalOwnerWritesAndTestSend_UseExactOwnerAndHideCredentials()
    {
        await using var database = new DatabaseInfrastructureFixture();
        await database.InitializeAsync();
        var identity = await SeedLegacyOwnerAsync(database);
        await CompleteOfflineAsync(database);
        await using var root = Factory(database);
        await using var host = root.WithWebHostBuilder(b => Configure(b, false));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = identity.Authorization;
        var form = "/api/forms/" + await CreateFormAsync(client, "route proof");
        await using var receiver = new StubWebHookReceiver();
        var url = receiver.UrlFor("owner");
        var standard = await FormRevisionAsync(client, form, url);
        await TenantRevisionAsync(client, url);
        await SubscriptionRevisionAsync(client, form);
        var call = await ExactOwnerAsync(client, form + "/webhooks", receiver);
        new Webhook(standard).Verify(call.Body, call.Headers);
        using var history = await client.GetAsync("/api/tenant-settings/webhooks/" + WebHookDestinations.Key(url) + "/deliveries", Ct);
        var tenant = await ReadAsync(history);
        Assert.Empty(tenant.GetProperty("items").EnumerateArray());
    }

    private static async Task<Identity> SeedLegacyOwnerAsync(DatabaseInfrastructureFixture db)
    {
        await using var root = Factory(db);
        var identity = await SeedIdentityAsync(root.Services, root.CreateClient);
        await BackgroundWork.Of(root.Services).StartAsync(Ct);
        await WaitForSettlementAsync(root.Services);
        await BackgroundWork.Of(root.Services).StopAsync(Ct);
        return identity;
    }

    private static async Task<string> FormRevisionAsync(HttpClient client, string form, string url)
    {
        var original = await TagAsync(client, form);
        using var create = await client.PostAsJsonAsync(form + "/webhook-endpoints", new
        { url, events = _created, customHeaders = new { Authorization = "synthetic-private-header" } }, Ct);
        var receipt = await ReadAsync(create);
        var created = await TagAsync(client, form);
        Assert.NotEqual(original, created);
        var endpoint = form + "/webhook-endpoints/" + receipt.GetProperty("endpoint").GetProperty("id").ToString();
        using var edit = await ChangeAsync(client, Conditional(HttpMethod.Put, endpoint, "\"1\""),
            new { url, events = _createdAndUpdated });
        edit.EnsureSuccessStatusCode();
        var current = await TagAsync(client, form);
        Assert.NotEqual(created, current);
        var clear = new { webHookSettingsJson = """{"Events":{}}""", name = "conflicting edit" };
        using var stale = await ChangeAsync(client, Conditional(HttpMethod.Patch, form, original), clear);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var tokenless = await ChangeAsync(client, Conditional(HttpMethod.Patch, form, null), clear);
        Assert.Equal(HttpStatusCode.Conflict, tokenless.StatusCode);
        using var rejectedFolder = await ChangeAsync(client, Conditional(HttpMethod.Patch, form, current),
            new { webHookSettingsJson = """{"Events":{}}""", folderId = "90000000000000" });
        Assert.False(rejectedFolder.IsSuccessStatusCode);
        Assert.Equal(current, await TagAsync(client, form));
        using var put = await ChangeAsync(client, Conditional(HttpMethod.Put, form, current), new { name = "kept webhook", isEnabled = true });
        var read = await ReadAsync(put);
        Assert.Contains(url, read.GetProperty("webHookSettingsJson").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-private-header", read.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(current, await TagAsync(client, form));
        return receipt.GetProperty("signingSecret").GetString()!;
    }

    private static async Task TenantRevisionAsync(HttpClient client, string url)
    {
        const string path = "/api/tenant-settings";
        var original = await TagAsync(client, path);
        var settings = new { events = new { FormCreated = new { isEnabled = true, webHookEndpoints = new[] { new { url } } } } };
        using var updated = await ChangeAsync(client, Conditional(HttpMethod.Patch, path, original), new { webHookSettings = settings, draftReviewMode = "read-only" });
        updated.EnsureSuccessStatusCode();
        Assert.NotEqual(original, await TagAsync(client, path));
        using var stale = await ChangeAsync(client, Conditional(HttpMethod.Patch, path, original), new
        { webHookSettings = new { events = new { } }, draftReviewMode = (string?)null, requireFolderAssignment = true });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var get = await client.GetAsync(path, Ct);
        var result = await ReadAsync(get);
        Assert.Equal("read-only", result.GetProperty("draftReviewMode").GetString());
        Assert.False(result.GetProperty("requireFolderAssignment").GetBoolean());
    }

    private static async Task SubscriptionRevisionAsync(HttpClient client, string form)
    {
        var path = form + "/webhooks/subscriptions";
        var initial = await TagAsync(client, path);
        const string url = "https://subscriptions.invalid/one";
        using var add = await ChangeAsync(client, Conditional(HttpMethod.Post, path, initial), new { eventName = "form_created", url });
        add.EnsureSuccessStatusCode();
        var removePath = path + "/form_created/" + WebHookDestinations.Key(url);
        using var stale = await ChangeAsync(client, Conditional(HttpMethod.Delete, removePath, initial), null);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var remove = await ChangeAsync(client, Conditional(HttpMethod.Delete, removePath, await TagAsync(client, path)), null);
        remove.EnsureSuccessStatusCode();
    }

    private static async Task<ReceivedWebHook> ExactOwnerAsync(HttpClient client, string hooks, StubWebHookReceiver receiver)
    {
        var selector = WebHookDestinations.Key(receiver.UrlFor("owner"));
        var key = RandomNumberGenerator.GetBytes(32);
        using var enroll = await client.PutAsJsonAsync(hooks + "/" + selector + "/signing", new { signingKey = Convert.ToBase64String(key) }, Ct);
        enroll.EnsureSuccessStatusCode();
        using var send = await client.PostAsJsonAsync(hooks + "/test", new { eventName = "form_created", destinationKey = selector }, Ct);
        Assert.Equal("delivered", (await ReadAsync(send)).GetProperty("outcome").GetString());
        var call = Assert.Single(receiver.Received);
        Assert.Equal("synthetic-private-header", call.Headers["Authorization"]);
        Assert.NotNull(call.Headers["X-Endatix-Signature"]);
        using var history = await client.GetAsync(hooks + "/" + selector + "/deliveries", Ct);
        var result = await ReadAsync(history);
        Assert.Equal("signed", Assert.Single(result.GetProperty("items").EnumerateArray()).GetProperty("signingState").GetString());
        return call;
    }

    private static async Task<string> TagAsync(HttpClient client, string path)
    {
        using var result = await client.GetAsync(path, Ct);
        result.EnsureSuccessStatusCode();
        return result.Headers.ETag!.Tag;
    }

    private static HttpRequestMessage Conditional(HttpMethod method, string path, string? tag)
    {
        var request = new HttpRequestMessage(method, path);
        if (tag is not null)
        { request.Headers.IfMatch.ParseAdd(tag); }
        return request;
    }

    private static async Task<HttpResponseMessage> ChangeAsync(HttpClient client, HttpRequestMessage request, object? value)
    {
        using (request)
        {
            if (value is not null)
            { request.Content = JsonContent.Create(value); }
            return await client.SendAsync(request, Ct);
        }
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Ct);
}
