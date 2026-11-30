using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Hosting.Outbox;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

[Collection(nameof(RestLaneJobsTestCollection))]
[Trait("Category", "Infrastructure")]
public sealed class OutboxPlanScopeTests(DbIntegrationFixture fixture)
{
    private const string TOPIC = "test.scoped";

    [Fact]
    public async Task Each_subscription_replays_its_own_plan_and_enqueues_in_its_resolved_tenant()
    {
        var token = TestContext.Current.CancellationToken;
        await using var host = await FanOutHost.StartAsync(fixture, new(false, services =>
        {
            services.AddOutboxJobSubscription(TOPIC, row => new First(row.Id), _ => 101);
            services.AddOutboxJobSubscription(TOPIC, row => new Second(row.Id), _ => 202);
        }), token);
        await host.InsertMessageAsync(new OutboxRow(47, TOPIC, 0), token);

        await DeliverAsync(host, token);
        await DeliverAsync(host, token);

        var rows = await host.Database.QueryAsync(
            """SELECT "JobType", "TenantId", "DedupKey" FROM jobs."BackgroundJobs" ORDER BY "TenantId" """,
            r => (r.GetString(0), r.GetInt64(1), r.GetString(2)), token);
        rows.Should().Equal(("Scoped", 101L, "47:Scoped"), ("scoped", 202L, "47:scoped"));
        var plans = await host.Database.QueryAsync(
            """SELECT "Subscription", "JobTenantId" FROM "OutboxRecipientPlans" WHERE "MessageId" = 47 AND "TenantId" = 0 ORDER BY "JobTenantId" """,
            r => (r.GetString(0), r.GetInt64(1)), token);
        plans.Should().Equal(("Scoped", 101L), ("scoped", 202L));
    }

    private static async Task DeliverAsync(FanOutHost host, CancellationToken token)
    {
        foreach (var subscription in host.Services.GetRequiredService<OutboxSubscriptions>().For(TOPIC))
        {
            await using var scope = host.Services.CreateAsyncScope();
            var consumer = scope.ServiceProvider.GetRequiredService<OutboxBrokerConsumer>();
            var message = new Envelope("47", TOPIC, "47", new Dictionary<string, string> { ["tenant"] = "0" });
            Assert.Equal(Outcome.Ack, await consumer.ConsumeAsync(subscription, message, token));
        }
    }

    private sealed record First(long Id) : IBackgroundJobPayload
    {
        public static string JobType => "Scoped";
    }

    private sealed record Second(long Id) : IBackgroundJobPayload
    {
        public static string JobType => "scoped";
    }
}
