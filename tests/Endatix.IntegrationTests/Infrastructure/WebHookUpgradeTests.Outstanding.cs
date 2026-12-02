using System.Net.Http.Json;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class WebHookUpgradeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfflineHandoff_WithPendingEventOrDelayedJob_DoesNotPublishReceipt(bool handedOff)
    {
        await using var db = new DatabaseInfrastructureFixture();
        await db.InitializeAsync();
        await using var receiver = new StubWebHookReceiver();
        await LeaveWorkAsync(db, receiver, handedOff);
        await CompleteOfflineAsync(db, expected: false);
        await using var restarted = Factory(db);
        Assert.Equal(WebHookSender.Legacy, restarted.Services.GetRequiredService<WebHookDeliverySelection>().Sender);
        Assert.Empty(receiver.Received);
    }

    private static async Task LeaveWorkAsync(DatabaseInfrastructureFixture db, StubWebHookReceiver receiver, bool handedOff)
    {
        await using var root = Factory(db);
        await using var producer = root.WithWebHostBuilder(b => Configure(b, true));
        var identity = await SeedIdentityAsync(producer.Services, producer.CreateClient);
        using var client = producer.CreateClient();
        client.DefaultRequestHeaders.Authorization = identity.Authorization;
        using var configured = await client.PatchAsJsonAsync("/api/tenant-settings", new
        {
            webHookSettings = new
            { events = new { FormCreated = new { isEnabled = true, webHookEndpoints = new[] { new { url = receiver.UrlFor("pending") } } } } }
        }, Ct);
        configured.EnsureSuccessStatusCode();
        await CreateFormAsync(client, "pending handoff");
        if (handedOff)
        {
            await BackgroundWork.Of(producer.Services).DeliverOutboxOnceAsync(Ct);
            using var scope = producer.Services.CreateScope();
            var jobs = scope.ServiceProvider.GetRequiredService<IJobsDbContext>().BackgroundJobs.Where(j => j.JobType == "WebHookDelivery");
            Assert.Equal(1, await jobs.ExecuteUpdateAsync(s => s.SetProperty(j => j.NextAttemptAt, DateTime.UtcNow.AddDays(1))
                .SetProperty(j => j.Status, Core.Abstractions.BackgroundJobs.JobStatus.Retrying), Ct));
        }
    }
}
