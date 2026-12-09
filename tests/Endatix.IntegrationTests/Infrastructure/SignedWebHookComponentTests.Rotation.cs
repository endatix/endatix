using System.Net;
using System.Security.Cryptography;
using System.Text;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Delivery.Persistence;
using Endatix.Modules.Integrations;
using Endatix.Modules.Integrations.Delivery;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using StandardWebhooks;

namespace Endatix.IntegrationTests;

public sealed partial class SignedWebHookComponentTests
{
    [Fact]
    public async Task PrepareAsync_RotatedEnrollments_PreviousKeysExpireAtTheirSeparateDeadlines()
    {
        await using var dedicated = await OwnDatabaseWebHost.StartAsync();
        var world = await dedicated.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var receiver = new StubWebHookReceiver();
        var now = DateTimeOffset.UtcNow;
        var clock = new FakeTimeProvider(now.AddMinutes(-2));
        await using var root = new EndatixWebApplicationFactory(dedicated.Database.ConnectionString, dedicated.Database.Provider);
        await using var host = root.WithWebHostBuilder(builder =>
        {
            ConfigureComponents(builder);
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock));
        });
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var url = receiver.UrlFor("rotated", HttpStatusCode.ServiceUnavailable);
        var first = await SeedAsync(services, world.Tenants.Single().Id, url);
        var current = await RotateAsync(services, first, now);
        await services.GetRequiredService<WebHookPlanner>().Read(first.Event).RunAsync(Ct);
        var job = (await services.GetRequiredService<DeliveryDbContext>().Deliveries.AsNoTracking().SingleAsync(Ct)).CurrentJobId!.Value;
        await ExecuteJobAsync(services, job);
        clock.SetUtcNow(now);
        await ExecuteJobAsync(services, job);
        clock.Advance(TimeSpan.FromMinutes(2));
        await ExecuteJobAsync(services, job);
        var posts = receiver.Received.ToArray();
        Assert.Equal(3, posts.Length);
        Assert.All(posts, call => new Webhook(current.Standard).Verify(call.Body, call.Headers));
        new Webhook(first.Standard).Verify(posts[0].Body, posts[0].Headers);
        new Webhook(first.Standard).Verify(posts[1].Body, posts[1].Headers);
        Assert.Single(posts[2].Headers["webhook-signature"]!.Split(' '));
        Assert.Equal(2, LegacySignatures(posts[0]).Length);
        Assert.Contains(Signature(posts[0], first.Legacy), LegacySignatures(posts[0]));
        Assert.All(posts.Skip(1), call => Assert.Equal(Signature(call, current.Legacy), Assert.Single(LegacySignatures(call))));
    }

    private static string[] LegacySignatures(ReceivedWebHook call) =>
        call.Headers["X-Endatix-Signature"]!.Split(',', StringSplitOptions.TrimEntries);

    private static string Signature(ReceivedWebHook call, byte[] key) => "v1=" + Convert.ToHexStringLower(
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{call.Headers["X-Endatix-Timestamp"]}.{call.Body}")));

    private static async Task<Seed> RotateAsync(IServiceProvider services, Seed first, DateTimeOffset now)
    {
        var trigger = WebHookEvent.Read(first.Event);
        var app = services.GetRequiredService<AppDbContext>();
        var form = await app.Forms.AsTracking().SingleAsync(f => f.Id == trigger.FormId, Ct);
        var db = services.GetRequiredService<IntegrationsDbContext>();
        var endpoint = await db.Endpoints.AsTracking().SingleAsync(e => e.FormId == form.Id, Ct);
        var key = WebHookDestinations.Key(endpoint.Url);
        var protector = services.GetRequiredService<WebHookKeyProtection>().For(form.TenantId, new(key, form.Id), endpoint.LegacyGeneration!.Value);
        var legacy = RandomNumberGenerator.GetBytes(32);
        form.UpdateWebHookSigning(key, protector.Protect(Convert.ToBase64String(legacy)), now.AddHours(-1));
        var standard = endpoint.IssueSecret(services.GetRequiredService<ISecretProtector>(), now.AddHours(-24).AddMinutes(2));
        await app.SaveChangesAsync(Ct);
        await db.SaveChangesAsync(Ct);
        return first with { Standard = standard, Legacy = legacy };
    }
}
