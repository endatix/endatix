using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class DeliveryModuleTests
{
    [Fact]
    public async Task ReconcileAsync_PurgedOrMismatchedJob_PreservesOpenAttempt()
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        var probe = new Probe { AtMostOnce = true };
        await using var node = await StartAsync(jobs, store, probe);
        using var scope = node.Services.CreateScope();
        var services = scope.ServiceProvider;
        var binding = await PlanAndOpenAsync(services, false);
        var rows = services.GetRequiredService<IJobsDbContext>().BackgroundJobs.Where(j => j.Id == binding.JobId);
        await rows.ExecuteUpdateAsync(set => set.SetProperty(j => j.Status, JobStatus.DeadLettered)
            .SetProperty(j => j.JobType, "DifferentJob"), Ct);
        await ScanAsync(services);
        await rows.ExecuteDeleteAsync(Ct);
        await ScanAsync(services);

        var db = services.GetRequiredService<DeliveryDbContext>();
        Assert.Equal("sending", (await db.Deliveries.AsNoTracking().SingleAsync(Ct)).Status);
        Assert.Null((await db.Attempts.AsNoTracking().SingleAsync(Ct)).Outcome);
        Assert.Empty(probe.Bodies);
    }

    [Fact]
    public async Task Retention_ExpiredDelivery_DeletesHistoryButKeepsSharedMessageUntilLastDeliveryExpires()
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var node = await StartAsync(jobs, store, new());
        using var scope = node.Services.CreateScope();
        var services = scope.ServiceProvider;
        var binding = await PlanAndOpenAsync(services, false);
        var db = services.GetRequiredService<DeliveryDbContext>();
        var attempt = await db.Attempts.SingleAsync(Ct);
        var port = services.GetRequiredService<IDeliveryWorkerPort>();
        await port.ReportAsync(new(binding, attempt.Id), new SendOutcome.Sent(), Ct);
        await services.GetRequiredService<IDeliveryPlanner>().PlanAsync(_destination with { TargetId = 2 }, Message("body"), Ct);
        var expired = DateTimeOffset.UtcNow.AddDays(-31);
        await db.Deliveries.Where(d => d.Id == binding.Delivery.DeliveryId)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.CompletedAt, expired), Ct);
        var retention = services.GetRequiredKeyedService<IRecurringJob>("DeliveryRetention");
        await retention.RunAsync(Ct);
        Assert.Empty(await db.Attempts.AsNoTracking().ToListAsync(Ct));
        Assert.Single(await db.Messages.AsNoTracking().ToListAsync(Ct));
        var remaining = await db.Deliveries.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(2, remaining.TargetId);
        await db.Deliveries.ExecuteUpdateAsync(set => set.SetProperty(d => d.Status, "blocked")
            .SetProperty(d => d.CompletedAt, expired), Ct);
        await retention.RunAsync(Ct);
        Assert.Equal("blocked_expired", (await db.Deliveries.AsNoTracking().SingleAsync(Ct)).LastErrorCode);
        await db.Deliveries.ExecuteUpdateAsync(set => set.SetProperty(d => d.CompletedAt, expired), Ct);
        await retention.RunAsync(Ct);
        Assert.Empty(await db.Messages.AsNoTracking().ToListAsync(Ct));
    }
}
