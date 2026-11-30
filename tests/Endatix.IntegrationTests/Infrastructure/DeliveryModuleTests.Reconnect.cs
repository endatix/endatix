using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.Modules.Delivery;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class DeliveryModuleTests
{
    [Fact]
    public async Task UnblockAsync_WorkerReblocksDuringFirstPage_LeavesItForNextReconnect()
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        var probe = new Probe { Preparation = new Preparation.Block("still_inactive") };
        await using var node = await StartAsync(jobs, store, probe);
        using var scope = node.Services.CreateScope();
        var services = scope.ServiceProvider;
        var planning = services.GetRequiredService<DeliveryPlanning>();
        for (var i = 1; i <= 101; i++)
        {
            await planning.SaveAsync(_destination with { TargetId = i }, Message("snapshot"), Ct);
        }
        var rows = services.GetRequiredService<DeliveryDbContext>().Deliveries;
        await rows.ExecuteUpdateAsync(set => set.SetProperty(d => d.Status, "blocked"), Ct);
        probe.RunBeforeBatchReturns = async job =>
        {
            using var worker = services.CreateScope();
            var handler = worker.ServiceProvider.GetRequiredKeyedService<IBackgroundJobHandler>(job.JobType);
            Assert.Equal(JobOutcome.Success, await handler.ExecuteAsync(job, Ct));
        };
        var planner = services.GetRequiredService<IDeliveryPlanner>();
        await planner.UnblockAsync(_destination.Producer, Ct);
        Assert.Equal(101, await rows.CountAsync(d => d.Run == 2, Ct));
        var reblocked = await rows.AsNoTracking().SingleAsync(d => d.Status == "blocked", Ct);
        await planner.UnblockAsync(_destination.Producer, Ct);
        Assert.Equal(reblocked.Id, (await rows.AsNoTracking().SingleAsync(d => d.Run == 3, Ct)).Id);
        Assert.Equal(101, await rows.CountAsync(d => d.Status == "pending", Ct));
    }

    [Fact]
    public async Task ReportAsync_RepeatableUncertainResponse_PreservesBoundedAttemptDiagnostics()
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        var probe = new Probe
        {
            Outcome = new SendOutcome.Uncertain
            {
                HttpStatus = 502,
                SafeResponseBody = new string('é', 1025),
                ResponseHeaders = new Dictionary<string, string> { ["retry-after"] = "5", ["Custom"] = "private" }
            }
        };
        await using var node = await StartAsync(jobs, store, probe);
        using var scope = node.Services.CreateScope();
        var services = scope.ServiceProvider;
        await services.GetRequiredService<IDeliveryPlanner>().PlanAsync(_destination, Message("body"), Ct);
        Assert.IsType<JobOutcome.Retry>(await ExecuteAsync(services));
        var row = await services.GetRequiredService<DeliveryDbContext>().Attempts.AsNoTracking().SingleAsync(Ct);
        Assert.Equal("retry", row.Outcome);
        Assert.Equal("send_uncertain", row.ErrorCode);
        Assert.Equal(502, row.HttpStatus);
        Assert.Equal(new string('é', 1024), row.ResponseBody);
        var headers = JsonSerializer.Deserialize<Dictionary<string, string>>(row.ResponseHeadersJson!);
        Assert.Equal("5", headers!["retry-after"]);
        Assert.Equal("[masked]", headers["Custom"]);
    }

    [Fact]
    public async Task ReportAsync_SuccessAfterRetry_ClearsSummaryAndKeepsAttemptHttpStatus()
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        var probe = new Probe { Outcome = new SendOutcome.Retry("busy") { HttpStatus = 503 } };
        await using var node = await StartAsync(jobs, store, probe);
        using var scope = node.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<DeliveryDbContext>();
        await services.GetRequiredService<IDeliveryPlanner>().PlanAsync(_destination, Message("body"), Ct);
        await ExecuteAsync(services);
        var retry = await db.Deliveries.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(503, retry.LastHttpStatus);
        Assert.Equal("busy", retry.LastErrorCode);
        probe.Outcome = new SendOutcome.Sent { HttpStatus = 204 };
        await ExecuteAsync(services);
        var sent = await db.Deliveries.AsNoTracking().SingleAsync(Ct);
        Assert.Equal("sent", sent.Status);
        Assert.Null(sent.LastErrorCode);
        Assert.Null(sent.LastHttpStatus);
        Assert.Equal(204, (await db.Attempts.AsNoTracking().SingleAsync(a => a.Outcome == "sent", Ct)).HttpStatus);
    }
}
