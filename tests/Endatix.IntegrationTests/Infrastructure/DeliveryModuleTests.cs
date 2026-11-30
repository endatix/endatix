using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Framework.Modules;
using Endatix.Hosting.Builders;
using Endatix.Infrastructure.Data.Locking;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Delivery;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Endatix.Modules.Jobs.Features.GetJob;
using Endatix.Persistence.PostgreSql.Locking;
using Endatix.Persistence.SqlServer.Locking;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

[Collection(nameof(JobStoreTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Lane", "Jobs")]
public sealed partial class DeliveryModuleTests(DbIntegrationFixture fixture)
{
    private static readonly string[] _retryThenResend = ["retry", "sent", "sent"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DeliveryDestination _destination = new(new(321, "test_producer", 85), "test_target", 0, "trigger");
    private static MessageInput Message(string body) => new("event", "test", "text/plain", body, DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task PlanAsync_OversizeMultibyte_DeduplicatesAndRefusesResendWithoutWork()
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var node = await StartAsync(jobs, store, new());
        using var scope = node.Services.CreateScope();
        var planner = scope.ServiceProvider.GetRequiredService<IDeliveryPlanner>();
        var db = scope.ServiceProvider.GetRequiredService<DeliveryDbContext>();
        var first = await planner.PlanAsync(_destination, Message(new string('é', 131073)), Ct);
        var duplicate = await planner.PlanAsync(_destination, Message("replacement"), Ct);
        await planner.PlanAsync(_destination with { TargetId = 2 }, Message("replacement"), Ct);
        var resend = await planner.ResendAsync(first, 7, Ct);

        Assert.Equal(first, duplicate);
        Assert.False(resend.IsSuccess);
        Assert.Contains("cannot be resent", Assert.Single(resend.Errors));
        Assert.Equal(262146, (await db.Messages.SingleAsync(Ct)).ContentBytes);
        Assert.Empty((await db.Messages.SingleAsync(Ct)).Content);
        Assert.All(await db.Deliveries.ToListAsync(Ct), row =>
        {
            Assert.Equal("content_too_large", row.LastErrorCode);
            Assert.Null(row.CurrentJobId);
            Assert.Equal(1, row.Run);
        });
        Assert.Empty(await db.Attempts.ToListAsync(Ct));
        Assert.Equal(0, await jobs.CountAsync("""SELECT count(*) FROM jobs."BackgroundJobs" """, Ct));
    }

    [Fact]
    public async Task ExecuteAsync_ExactCap_RetriesThroughJobsThenResendsSavedContent()
    {
        await using var jobs = await JobsTestDatabase.CreateAsync(fixture, Ct);
        await using var store = await JobsTestDatabase.CreateAsync(fixture, Ct);
        var probe = new Probe { RetryFirst = true, RunInProcess = true };
        await using var node = await StartAsync(jobs, store, probe);
        using var scope = node.Services.CreateScope();
        var planner = scope.ServiceProvider.GetRequiredService<IDeliveryPlanner>();
        var db = scope.ServiceProvider.GetRequiredService<DeliveryDbContext>();
        var body = new string('é', 131072);
        var run = await planner.PlanAsync(_destination, Message(body), Ct);
        var first = await db.Deliveries.AsNoTracking().SingleAsync(Ct);
        await jobs.WaitForStatusAsync(first.CurrentJobId!.Value, JobStatus.Completed, Ct);
        await planner.PlanAsync(_destination, Message("different body"), Ct);
        var resend = await planner.ResendAsync(run, 55, Ct);
        var next = await db.Deliveries.AsNoTracking().SingleAsync(Ct);
        await jobs.WaitForStatusAsync(next.CurrentJobId!.Value, JobStatus.Completed, Ct);

        var attempts = await db.Attempts.AsNoTracking().OrderBy(a => a.AttemptNo).ToListAsync(Ct);
        Assert.Equal(2, resend.Value.Run);
        Assert.Equal(_retryThenResend, attempts.Select(a => a.Outcome));
        Assert.Equal(55, attempts[^1].TriggeredByUserId);
        Assert.True(attempts[^1].IsManualResend);
        Assert.Equal(3, probe.Bodies.Count);
        Assert.All(probe.Bodies, value => Assert.Equal(body, value));
        Assert.Equal(0, await jobs.CountAsync("SELECT count(*) FROM information_schema.tables WHERE table_schema='delivery'", Ct));
        Assert.Equal(0, await store.CountAsync("SELECT count(*) FROM information_schema.tables WHERE table_schema='jobs'", Ct));
    }

    private static Task<JobsTestNode> StartAsync(JobsTestDatabase jobs, JobsTestDatabase store, Probe probe)
    {
        Dictionary<string, string?> settings = new()
        {
            ["Endatix:BackgroundJobs:RunInProcess"] = probe.RunInProcess.ToString(),
            ["ConnectionStrings:DefaultConnection_DbProvider"] = jobs.Provider.ToString(),
            ["ConnectionStrings:DefaultConnection"] = jobs.ConnectionString,
            ["ConnectionStrings:DeliveryStore"] = store.ConnectionString,
            ["Endatix:Delivery:ConnectionStringName"] = "DeliveryStore"
        };
        return JobsTestNode.Create(jobs, settings, services =>
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            services.AddSingleton<ITransactionLock>(jobs.Provider == TestDatabaseProvider.SqlServer
                ? new SqlServerTransactionLock() : new PostgreSqlTransactionLock());
            services.AddSingleton(probe);
            var queue = services.Last(d => d.ServiceType == typeof(IBackgroundJobQueue)).ImplementationType!;
            services.AddScoped<IBackgroundJobQueue>(sp => new InterruptibleQueue(
                (IBackgroundJobQueue)ActivatorUtilities.CreateInstance(sp, queue), probe));
            services.AddScoped<IDeliveryTarget, TestTarget>();
            if (probe.Routed)
            {
                services.AddDeliveryJobType(_destination.TargetKind, "TestChannelRun");
            }
            services.AddMediatR(options => options.RegisterServicesFromAssemblyContaining<GetJobQuery>());
            services.AddScoped<IDeliveryJobStatus, DeliveryJobStatus>();
            DeliveryModule.Instance.ConfigureServices(new EndatixModuleBuilder(services, config));
        }).StartedAsync(Ct);
    }

    private sealed class Probe
    {
        public Interruption Interrupt { get; set; }
        public Func<BackgroundJobContext, Task>? RunBeforeBatchReturns { get; set; }
        public List<string> Bodies { get; } = [];
        public bool RetryFirst { get; init; }
        public bool RunInProcess { get; init; }
        public bool AtMostOnce { get; init; }
        public bool Routed { get; init; }
        public Preparation? Preparation { get; set; }
        public SendOutcome? Outcome { get; set; }
    }

    private sealed record Request(DeliveryClaim Claim) : PreparedRequest;

    private sealed class TestTarget(Probe probe, IServiceScopeFactory scopes) : IDeliveryTarget
    {
        public string TargetKind => _destination.TargetKind;
        public bool AtMostOnce => probe.AtMostOnce;
        public Task<Preparation> PrepareAsync(DeliveryClaim claim, CancellationToken ct) =>
            Task.FromResult(probe.Preparation ?? new Preparation.Ready(new Request(claim)));

        public async Task<SendOutcome> SendAsync(PreparedRequest request, CancellationToken ct)
        {
            var claim = ((Request)request).Claim;
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DeliveryDbContext>();
            var row = await db.Deliveries.AsNoTracking().SingleAsync(d => d.Id == claim.Binding.Delivery.DeliveryId, ct);
            Assert.Equal(claim.Binding.JobId, row.CurrentJobId);
            Assert.Equal("sending", row.Status);
            Assert.True(await db.Attempts.AnyAsync(a => a.DeliveryId == row.Id && a.Run == row.Run && a.Outcome == null, ct));
            probe.Bodies.Add(claim.Message.Content);
            return probe.Outcome ?? (probe.RetryFirst && probe.Bodies.Count == 1
                ? new SendOutcome.Retry("busy", DateTimeOffset.UtcNow) : new SendOutcome.Sent());
        }
    }
}
