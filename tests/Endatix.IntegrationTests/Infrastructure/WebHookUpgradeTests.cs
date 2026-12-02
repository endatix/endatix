using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Delivery.Persistence;
using Endatix.Modules.Integrations;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StandardWebhooks;

namespace Endatix.IntegrationTests;

[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Lane", "Jobs")]
public sealed partial class WebHookUpgradeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullDrain_RestartSelectsOneSubscriber_InFlightWorkCannotCrossTheHandoff(bool queued)
    {
        await using var database = new DatabaseInfrastructureFixture();
        await database.InitializeAsync();
        await using var sink = new StubWebHookReceiver();
        var url = sink.UrlFor("delivery");
        var identity = await LegacyAsync(database, sink, queued);
        await CompleteOfflineAsync(database);
        await AssertIncompatibleAsync(database, identity, queued);
        Assert.Single(sink.Received);
        await using var root = Factory(database);
        await using var host = root.WithWebHostBuilder(b => Configure(b, queued));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = identity.Authorization;
        await BackgroundWork.Of(host.Services).StartAsync(Ct);
        var form = await CreateFormAsync(client, "after");
        await WaitForPostsAsync(sink, 3);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<DeliveryDbContext>();
        Assert.Equal(2, await db.Deliveries.CountAsync(Ct));
        var endpoint = await services.GetRequiredService<IntegrationsDbContext>().Endpoints.AsNoTracking().SingleAsync(e => e.Url == url, Ct);
        var secret = endpoint.SigningSecrets(services.GetRequiredService<ISecretProtector>(), DateTimeOffset.UtcNow).Single();
        var sent = sink.Received.Skip(1).ToArray();
        Assert.All(sent, call => new Webhook(secret).Verify(call.Body, call.Headers));
        Assert.Equal(2, sent.Select(call => call.HookId).Distinct().Count());
        Assert.Single(sent, call => JsonDocument.Parse(call.Body).RootElement.GetProperty("payload").GetProperty("formId").GetString() == form);
        Assert.Single(services.GetServices<IOutboxIntegrationEventHandler>().OfType<SelectedWebHookSubscriber>());
        Assert.Single(services.GetRequiredService<OutboxSubscriptions>().For("form.created"),
            subscription => subscription.JobType == "PlanWebHookDeliveries");
        Assert.Equal(WebHookSender.Rows, services.GetRequiredService<WebHookDeliverySelection>().Sender);
        await BackgroundWork.Of(host.Services).StopAsync(Ct);
        Assert.Equal(3, sink.Received.Count);
    }

    private static EndatixWebApplicationFactory Factory(DatabaseInfrastructureFixture db) => new(Unpooled(db), db.Provider);

    private static void Configure(IWebHostBuilder builder, bool queued)
    {
        builder.UseSetting("Endatix:Outbox:DeliverToJobQueue", queued.ToString());
        builder.UseSetting(StubWebHookReceiver.AllowPrivateNetworkTargetsSetting, "true");
        builder.UseSetting("Endatix:BackgroundJobs:IdleWaitTimeSeconds", "1");
    }

    private static async Task<Identity> LegacyAsync(DatabaseInfrastructureFixture database, StubWebHookReceiver sink, bool queued)
    {
        await using var root = Factory(database);
        await using var host = root.WithWebHostBuilder(b => Configure(b, queued));
        var identity = await SeedIdentityAsync(host.Services, host.CreateClient);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = identity.Authorization;
        using var setup = await client.PatchAsJsonAsync("/api/tenant-settings", new
        {
            webHookSettings = new { events = new { FormCreated = new { isEnabled = true, webHookEndpoints = new[] { new { url = sink.UrlFor("delivery") } } } } }
        }, Ct);
        setup.EnsureSuccessStatusCode();
        await BackgroundWork.Of(host.Services).StartAsync(Ct);
        using var pause = sink.HoldNextResponse();
        await CreateFormAsync(client, "before");
        await pause.Received.WaitAsync(TimeSpan.FromSeconds(45), Ct);
        Assert.False(await IntegrationsModule.CompleteWebhookCutoverAsync(host.Services, _ => Task.CompletedTask, Ct));
        pause.Release();
        await WaitForSettlementAsync(host.Services);
        await BackgroundWork.Of(host.Services).StopAsync(Ct);
        Assert.Null(Assert.Single(sink.Received).Headers["webhook-signature"]);
        return identity;
    }

    private static async Task WaitForSettlementAsync(IServiceProvider provider)
    {
        var settled = await JobsTestWait.UntilAsync(async () =>
        {
            using var scope = provider.CreateScope();
            var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var jobs = scope.ServiceProvider.GetRequiredService<Modules.Jobs.Persistence.IJobsDbContext>();
            return !await app.OutboxMessages.AnyAsync(m => m.Status != OutboxMessageStatus.Sent, Ct)
                && !await jobs.BackgroundJobs.AnyAsync(j => j.JobType == "WebHookDelivery" && (int)j.Status < 3, Ct);
        }, TimeSpan.FromSeconds(45), Ct);
        Assert.True(settled);
    }

    private static async Task<Identity> SeedIdentityAsync(IServiceProvider services, Func<HttpClient> client)
    {
        var seed = new IntegrationSeedBuilder(services);
        var options = IntegrationWorldOptions.SingleTenant;
        var world = new IntegrationTestWorld
        {
            Options = options,
            Services = services,
            Seed = seed,
            CreateClientFactory = client,
            SeedResult = await seed.SeedStandardAsync(options.SeedOptions, cancellationToken: Ct)
        };
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        var tenant = world.Tenants.Single().Id;
        using var scope = services.CreateScope();
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (!await app.TenantSettings.AnyAsync(s => s.TenantId == tenant, Ct))
        {
            app.TenantSettings.Add(new(tenant));
            await app.SaveChangesAsync(Ct);
        }
        return new(tenant, admin.DefaultRequestHeaders.Authorization!);
    }

    private sealed record Identity(long Tenant, AuthenticationHeaderValue Authorization);

    private static async Task<string> CreateFormAsync(HttpClient client, string name)
    {
        using var response = await client.PostAsJsonAsync("/api/forms", new { name, isEnabled = true, formDefinitionSchema = new { pages = Array.Empty<object>() } }, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString()!;
    }

    private static async Task WaitForPostsAsync(StubWebHookReceiver sink, int count) =>
        Assert.True(await JobsTestWait.UntilAsync(() => Task.FromResult(sink.Received.Count >= count), TimeSpan.FromSeconds(45), Ct));
}
