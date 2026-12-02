using System.Net.Http.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Outbox.Engine;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class WebHookUpgradeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnmarkedOptOut_OnlyInlineCanClaim_QueuedWorkIsPreserved(bool queued)
    {
        await using var db = new DatabaseInfrastructureFixture();
        await db.InitializeAsync();
        await using var receiver = new StubWebHookReceiver();
        await using var root = Factory(db);
        await using var host = root.WithWebHostBuilder(b =>
        {
            Configure(b, queued);
            b.UseSetting("Endatix:FeatureFlags:JobsModule", "false");
        });
        var identity = await SeedIdentityAsync(host.Services, host.CreateClient);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = identity.Authorization;
        using var configured = await client.PatchAsJsonAsync("/api/tenant-settings", new
        {
            webHookSettings = new
            { events = new { FormCreated = new { isEnabled = true, webHookEndpoints = new[] { new { url = receiver.UrlFor("legacy") } } } } }
        }, Ct);
        configured.EnsureSuccessStatusCode();
        await CreateFormAsync(client, "jobs off");
        BackgroundWork.Of(host.Services).StartRelay();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var gate = scope.ServiceProvider.GetRequiredService<IOutboxRelayGate>();
            Assert.Equal(!queued, await gate.IsRelayEnabledAsync(Ct));
        }
        if (!queued)
        { await WaitForPostsAsync(receiver, 1); }
        await BackgroundWork.Of(host.Services).StopAsync(Ct);
        using var verify = host.Services.CreateScope();
        var row = await verify.ServiceProvider.GetRequiredService<AppDbContext>().OutboxMessages.AsNoTracking().SingleAsync(m => m.EventType == "form.created", Ct);
        Assert.Equal(queued ? OutboxMessageStatus.Pending : OutboxMessageStatus.Sent, row.Status);
        Assert.Null(row.LockedBy);
        Assert.Equal(queued ? 0 : 1, receiver.Received.Count);
    }
}
