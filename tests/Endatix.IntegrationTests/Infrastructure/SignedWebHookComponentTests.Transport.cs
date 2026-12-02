using System.Net;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Delivery.Persistence;
using Endatix.Modules.Integrations.Delivery;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class SignedWebHookComponentTests
{
    [Theory]
    [InlineData(false, "failed", 0)]
    [InlineData(true, "dead_lettered", 1)]
    public async Task ExecuteAsync_RefusedAddressOrGone_DoesNotSpendAnotherAttempt(bool allowLoopback, string status, int posts)
    {
        await using var dedicated = await OwnDatabaseWebHost.StartAsync();
        var world = await dedicated.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var receiver = new StubWebHookReceiver();
        await using var root = new EndatixWebApplicationFactory(dedicated.Database.ConnectionString, dedicated.Database.Provider);
        await using var host = root.WithWebHostBuilder(b =>
        {
            ConfigureComponents(b);
            b.UseSetting(StubWebHookReceiver.AllowPrivateNetworkTargetsSetting, allowLoopback.ToString());
        });
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var seed = await SeedAsync(services, world.Tenants.Single().Id, receiver.UrlFor("gone", HttpStatusCode.Gone));
        await services.GetRequiredService<WebHookPlanner>().Read(seed.Event).RunAsync(Ct);
        var db = services.GetRequiredService<DeliveryDbContext>();
        var before = await db.Deliveries.AsNoTracking().SingleAsync(Ct);
        var result = await ExecuteJobAsync(services, before.CurrentJobId!.Value);
        if (!allowLoopback)
        {
            Assert.Equal("The webhook endpoint address is not allowed.", Assert.IsType<JobOutcome.Failed>(result).Reason);
        }
        Assert.Equal(status, (await db.Deliveries.AsNoTracking().SingleAsync(Ct)).Status);
        Assert.Single(await db.Attempts.ToListAsync(Ct));
        Assert.Equal(posts, receiver.Received.Count);
    }
}
