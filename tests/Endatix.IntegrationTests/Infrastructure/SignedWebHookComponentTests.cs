using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Delivery;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Endatix.Modules.Integrations;
using Endatix.Modules.Integrations.Delivery;
using Endatix.Modules.Integrations.Persistence;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StandardWebhooks;

namespace Endatix.IntegrationTests;

[Collection(nameof(JobsHostTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Lane", "Jobs")]
public sealed partial class SignedWebHookComponentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PrepareAndSend_EnrolledEndpoint_OneDualSignedPostDespiteLostReport()
    {
        await using var dedicated = await OwnDatabaseWebHost.StartAsync();
        var world = await dedicated.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var receiver = new StubWebHookReceiver();
        await using var root = new EndatixWebApplicationFactory(dedicated.Database.ConnectionString, dedicated.Database.Provider);
        await using var host = root.WithWebHostBuilder(ConfigureComponents);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var seed = await SeedAsync(services, world.Tenants.Single().Id, receiver.UrlFor("enrolled"));
        await services.GetRequiredService<WebHookPlanner>().Read(seed.Event).RunAsync(Ct);
        var delivery = services.GetRequiredService<DeliveryDbContext>();
        var row = await delivery.Deliveries.AsNoTracking().SingleAsync(Ct);
        var binding = new RunBinding(row.Identity, row.CurrentJobId!.Value) { JobType = WebHookDeliveryServices.JOB };
        var budget = await ClaimLastAttemptAsync(services, binding);
        await SendWithoutReportAsync(services, binding);
        VerifyReceipt(Assert.Single(receiver.Received), seed);
        Assert.Single(await services.GetRequiredService<AppDbContext>().WebHookAttempts.ToListAsync(Ct));

        // Model the last worker loss after HTTP acceptance. Do not invoke the callback.
        var jobs = services.GetRequiredService<IBackgroundJobStateRepository>();
        Assert.True(await jobs.TryDeadLetterSpentAsync(new(binding.JobId, budget.MaxAttempts),
            new("The last worker stopped.", DateTime.UtcNow, budget.Retention), Ct));
        await using var restarted = root.WithWebHostBuilder(ConfigureComponents);
        await using var after = restarted.Services.CreateAsyncScope();
        var scan = after.ServiceProvider.GetRequiredKeyedService<IRecurringJob>("DeliveryReconciliation");
        await scan.RunAsync(Ct);
        await scan.RunAsync(Ct);
        Assert.Equal("dead_lettered", (await delivery.Deliveries.AsNoTracking().SingleAsync(Ct)).Status);
        Assert.Equal("lost", (await delivery.Attempts.AsNoTracking().SingleAsync(Ct)).Outcome);
        Assert.Single(receiver.Received);
    }

    private static async Task<BackgroundJobTypePolicy> ClaimLastAttemptAsync(IServiceProvider services, RunBinding binding)
    {
        var policy = services.GetRequiredService<JobTypePolicies>().For(binding.JobType);
        Assert.Equal(8, policy.MaxAttempts);
        Assert.Equal(TimeSpan.FromDays(3), policy.Retention);
        Assert.Equal(new double[] { 5, 300, 1800, 7200, 18000, 36000, 36000 }, policy.RetryDelays!.Select(d => d.TotalSeconds));
        var store = services.GetRequiredService<IBackgroundJobStateRepository>();
        for (var n = 1; n <= policy.MaxAttempts; n++)
        {
            var attempt = await store.TryClaimAsync(new(binding.JobId, [binding.JobType], DateTime.UtcNow, n > 1), Ct);
            Assert.Equal(n, attempt?.AttemptCount);
        }
        return policy;
    }

    private static void ConfigureComponents(IWebHostBuilder builder)
    {
        builder.UseSetting(StubWebHookReceiver.AllowPrivateNetworkTargetsSetting, "true");
        builder.ConfigureTestServices(services =>
        {
            IntegrationsModule.RegisterDeliveryComponents(services);
            services.AddDeliveryJobType("webhook", WebHookDeliveryServices.JOB);
        });
    }

    private static async Task SendWithoutReportAsync(IServiceProvider services, RunBinding binding)
    {
        var worker = services.GetRequiredService<IDeliveryWorkerPort>();
        var claim = Assert.IsType<DeliveryClaim>(await worker.ClaimAsync(binding, Ct));
        var ready = Assert.IsType<Preparation.Ready>(await worker.PrepareAsync(claim, Ct));
        Assert.NotNull(await worker.OpenAttemptAsync(claim, new(ready.RequestHeaders), Ct));
        var target = services.GetServices<IDeliveryTarget>().Single(t => t.TargetKind == "webhook");
        Assert.IsType<SendOutcome.Sent>(await target.SendAsync(ready.Request, Ct));
    }

    private static void VerifyReceipt(ReceivedWebHook received, Seed seed)
    {
        new Webhook(seed.Standard).Verify(received.Body, received.Headers);
        var stamp = received.Headers["X-Endatix-Timestamp"];
        var expected = HMACSHA256.HashData(seed.Legacy, Encoding.UTF8.GetBytes($"{stamp}.{received.Body}"));
        Assert.Equal("v1=" + Convert.ToHexStringLower(expected), received.Headers["X-Endatix-Signature"]);
        Assert.Equal(seed.Event.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), received.HookId);
        Assert.Equal(received.HookId, received.Headers["webhook-id"]);
        Assert.Equal(WebHookEvent.Read(seed.Event).Message.Content, received.Body);
    }

    private static async Task<Seed> SeedAsync(IServiceProvider services, long tenant, string url)
    {
        var app = services.GetRequiredService<AppDbContext>();
        var settings = new WebHookConfiguration
        { Events = { ["FormCreated"] = new() { IsEnabled = true, WebHookEndpoints = [new() { Url = url }] } } };
        var form = Form.Create(new(tenant, "Webhook receiver", WebHookSettingsJson: JsonSerializer.Serialize(settings)));
        app.Forms.Add(form);
        await app.SaveChangesAsync(Ct);
        var legacy = Enroll(services, form, url);
        var row = new OutboxMessage("form.created", JsonSerializer.Serialize(new { formId = form.Id }), tenant, DateTime.UtcNow, 1);
        app.OutboxMessages.Add(row);
        await app.SaveChangesAsync(Ct);
        await services.GetRequiredService<EndpointBackfill>().RunAsync(Ct);
        var db = services.GetRequiredService<IntegrationsDbContext>();
        var endpoint = await db.Endpoints.SingleAsync(e => e.FormId == form.Id, Ct);
        return new(new OutboxMessageView(row), endpoint.SigningSecrets(services.GetRequiredService<ISecretProtector>(),
            DateTimeOffset.UtcNow).Single(), legacy);
    }

    private static byte[] Enroll(IServiceProvider services, Form form, string url)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var name = WebHookDestinations.Key(url);
        var entry = form.WebHookSigning.Require(name, form.WebHookVersion);
        var protector = services.GetRequiredService<WebHookKeyProtection>().For(form.TenantId, new(name, form.Id), entry.Generation);
        form.UpdateWebHookSigning(name, protector.Protect(Convert.ToBase64String(key)), DateTimeOffset.UtcNow);
        return key;
    }

    private sealed record Seed(OutboxMessageView Event, string Standard, byte[] Legacy);
}
