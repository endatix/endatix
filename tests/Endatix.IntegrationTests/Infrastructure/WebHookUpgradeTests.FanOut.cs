using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Delivery.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StandardWebhooks;

namespace Endatix.IntegrationTests;

public sealed partial class WebHookUpgradeTests
{
    private static readonly string[] _updated = ["form_updated"];
    [Fact]
    public async Task MarkedAPI_TenantAndFormBothReceiveTheEvent_OnlyFailingDestinationRetries()
    {
        await using var database = new DatabaseInfrastructureFixture();
        await database.InitializeAsync();
        var identity = await SeedLegacyOwnerAsync(database);
        await CompleteOfflineAsync(database);
        await using var root = Factory(database);
        await using var host = root.WithWebHostBuilder(b => Configure(b, true));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = identity.Authorization;
        var form = "/api/forms/" + await CreateFormAsync(client, "fan-out");
        await using var sink = new StubWebHookReceiver();
        var tenantSecret = await SubscribeAsync(client, "/api/tenant-settings", sink.UrlFor("tenant"));
        var formSecret = await SubscribeAsync(client, form, sink.UrlFor("form", HttpStatusCode.ServiceUnavailable));
        using var update = await client.PatchAsJsonAsync(form, new { name = "updated" }, Ct);
        update.EnsureSuccessStatusCode();
        await BackgroundWork.Of(host.Services).StartAsync(Ct);
        Assert.True(await JobsTestWait.UntilAsync(() => Task.FromResult(sink.CountFor("form") == 1), TimeSpan.FromSeconds(45), Ct));
        sink.UrlFor("form");
        await WaitForPostsAsync(sink, 3);
        await BackgroundWork.Of(host.Services).StopAsync(Ct);
        var tenantPost = Assert.Single(sink.Received, call => call.Path == "tenant");
        new Webhook(tenantSecret).Verify(tenantPost.Body, tenantPost.Headers);
        var formPosts = sink.Received.Where(call => call.Path == "form").ToArray();
        Assert.Equal(2, formPosts.Length);
        Assert.All(formPosts, call => new Webhook(formSecret).Verify(call.Body, call.Headers));
        Assert.All(formPosts, call => Assert.Equal(tenantPost.Body, call.Body));
        Assert.NotEqual(formPosts[0].Headers["webhook-signature"], formPosts[1].Headers["webhook-signature"]);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeliveryDbContext>();
        Assert.Equal(1, await db.Messages.CountAsync(Ct));
        Assert.Equal(2, await db.Deliveries.CountAsync(d => d.Status == "sent", Ct));
        Assert.Equal(3, await db.Attempts.CountAsync(Ct));
    }

    private static async Task<string> SubscribeAsync(HttpClient client, string owner, string url)
    {
        using var response = await client.PostAsJsonAsync(owner + "/webhook-endpoints", new { url, events = _updated }, Ct);
        return (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("signingSecret").GetString()!;
    }
}
