using System.Net;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Endatix.Modules.Integrations.Delivery;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Endatix.IntegrationTests;

public sealed partial class SignedWebHookComponentTests
{
    [Fact]
    public async Task ExecuteAsync_RepeatedPlanRetryAndManualResend_RetainsMessageAndRefreshesBothSignatures()
    {
        await using var db = await OwnDatabaseWebHost.StartAsync();
        var world = await db.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Ct);
        await using var receiver = new StubWebHookReceiver();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(-4));
        await using var root = new EndatixWebApplicationFactory(db.Database.ConnectionString, db.Database.Provider);
        await using var host = root.WithWebHostBuilder(builder =>
        {
            ConfigureComponents(builder);
            builder.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(clock));
        });
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var seed = await SeedAsync(services, world.Tenants.Single().Id, receiver.UrlFor("retry", HttpStatusCode.ServiceUnavailable));
        var plan = services.GetRequiredService<WebHookPlanner>().Read(seed.Event);
        await plan.RunAsync(Ct);
        await plan.RunAsync(Ct);
        var row = await services.GetRequiredService<DeliveryDbContext>().Deliveries.AsNoTracking().SingleAsync(Ct);
        Assert.IsType<JobOutcome.Retry>(await ExecuteJobAsync(services, row.CurrentJobId!.Value));
        receiver.UrlFor("retry");
        clock.Advance(TimeSpan.FromMinutes(7));
        Assert.IsType<JobOutcome.Succeeded>(await ExecuteJobAsync(services, row.CurrentJobId.Value));
        var resent = await services.GetRequiredService<IDeliveryPlanner>().ResendAsync(row.Identity, 73, Ct);
        Assert.True(resent.IsSuccess);
        var current = await services.GetRequiredService<DeliveryDbContext>().Deliveries.AsNoTracking().SingleAsync(Ct);
        Assert.IsType<JobOutcome.Succeeded>(await ExecuteJobAsync(services, current.CurrentJobId!.Value));
        Assert.Equal(3, receiver.Received.Count);
        Assert.All(receiver.Received, call => VerifyReceipt(call, seed));
        Assert.NotEqual(receiver.Received.First().Headers["webhook-signature"], receiver.Received.Last().Headers["webhook-signature"]);
    }

    private static async Task<JobOutcome> ExecuteJobAsync(IServiceProvider services, long jobId)
    {
        var row = await services.GetRequiredService<IJobsDbContext>().BackgroundJobs.AsNoTracking().SingleAsync(j => j.Id == jobId, Ct);
        Assert.Equal(WebHookDeliveryServices.JOB, row.JobType);
        var job = new BackgroundJobContext(row.Id, row.JobType, row.TenantId, row.PayloadJson, 1);
        return await services.GetRequiredKeyedService<IBackgroundJobHandler>(row.JobType).ExecuteAsync(job, Ct);
    }
}
