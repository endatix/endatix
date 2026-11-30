using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Hosting.Outbox;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Messaging;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

[Collection(nameof(RestLaneJobsTestCollection))]
[Trait("Category", "Infrastructure")]
public sealed class OutboxRecipientPlanTests(DbIntegrationFixture fixture)
{
    private const string TOPIC = "test.recipients";
    private const long MESSAGE_ID = 173;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recovery_after_plan_or_job_commit_uses_first_recipients(bool interruptEnqueue)
    {
        var ct = TestContext.Current.CancellationToken;
        var recipients = new Recipients("A");
        await using var host = await HostAsync(recipients, ct);
        await using var scope = host.Services.CreateAsyncScope();
        var durable = scope.ServiceProvider.GetRequiredService<IBackgroundJobQueue>();
        var interrupted = Substitute.For<IBackgroundJobQueue>();
        interrupted.EnqueueManyAsync(Arg.Any<IReadOnlyList<BackgroundJobRequest>>(), ct).Returns(async call =>
        {
            if (!interruptEnqueue)
            {
                await durable.EnqueueManyAsync(call.ArgAt<IReadOnlyList<BackgroundJobRequest>>(0), ct);
            }
            return await Task.FromException<IReadOnlyList<long>>(new IOException("Enqueue interrupted"));
        });
        await Assert.ThrowsAsync<IOException>(() => DeliverAsync(host, ct, interrupted));
        Assert.Equal(interruptEnqueue ? 0 : 1, (await KeysAsync(host, ct)).Count);

        recipients.Current = ["A", "B"];
        Assert.Equal(Outcome.Ack, await DeliverAsync(host, ct));

        (await KeysAsync(host, ct)).Should().Equal("173:A");
        Assert.Equal(1, recipients.Reads);
    }

    [Fact]
    public async Task Redelivery_resumes_at_the_first_uncommitted_batch()
    {
        var ct = TestContext.Current.CancellationToken;
        var recipients = new Recipients([.. Enumerable.Range(1, 129).Select(index => $"recipient-{index}")]);
        await using var host = await HostAsync(recipients, ct);
        var batches = new List<int>();
        var queue = Substitute.For<IBackgroundJobQueue>();
        queue.EnqueueManyAsync(Arg.Any<IReadOnlyList<BackgroundJobRequest>>(), ct).Returns(call =>
        {
            batches.Add(call.ArgAt<IReadOnlyList<BackgroundJobRequest>>(0).Count);
            return batches.Count == 2
                ? Task.FromException<IReadOnlyList<long>>(new IOException("Enqueue interrupted"))
                : Task.FromResult<IReadOnlyList<long>>([]);
        });

        await Assert.ThrowsAsync<IOException>(() => DeliverAsync(host, ct, queue));
        Assert.Equal(Outcome.Ack, await DeliverAsync(host, ct, queue));

        batches.Should().Equal(128, 1, 1);
        Assert.Equal(1, recipients.Reads);
    }

    [Fact]
    public async Task Redelivery_preserves_an_empty_plan()
    {
        var ct = TestContext.Current.CancellationToken;
        var recipients = new Recipients();
        await using var host = await HostAsync(recipients, ct);
        Assert.Equal(Outcome.Ack, await DeliverAsync(host, ct));

        recipients.Current = ["B"];
        Assert.Equal(Outcome.Ack, await DeliverAsync(host, ct));

        (await KeysAsync(host, ct)).Should().BeEmpty();
        Assert.Equal(1, recipients.Reads);
    }

    [Fact]
    public async Task Concurrent_planners_enqueue_only_the_winning_recipient_set()
    {
        var ct = TestContext.Current.CancellationToken;
        var recipients = new Recipients { Race = true };
        await using var host = await HostAsync(recipients, ct);

        var outcomes = await Task.WhenAll(DeliverAsync(host, ct), DeliverAsync(host, ct));

        Assert.All(outcomes, outcome => Assert.Equal(Outcome.Ack, outcome));
        (await KeysAsync(host, ct)).Should().ContainSingle().Which.Should().BeOneOf("173:A", "173:B");
        Assert.Equal(2, recipients.Reads);
    }

    private async Task<FanOutHost> HostAsync(Recipients recipients, CancellationToken token)
    {
        var host = await FanOutHost.StartAsync(fixture, new(false, services =>
        {
            services.AddSingleton(recipients);
            services.AddOutboxJobSubscription<DeliveryPayload, Expander>(TOPIC);
        }), token);
        await host.InsertMessageAsync(new OutboxRow(MESSAGE_ID, TOPIC, 5), token);
        return host;
    }

    private static async Task<Outcome> DeliverAsync(FanOutHost host, CancellationToken token, IBackgroundJobQueue? queue = null)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var consumer = new OutboxBrokerConsumer(sp.GetRequiredService<IRepository<OutboxMessage>>(),
            sp.GetRequiredService<OutboxRecipientPlans>(), queue ?? sp.GetRequiredService<IBackgroundJobQueue>());
        var subscription = sp.GetRequiredService<OutboxSubscriptions>().For(TOPIC).Single();
        return await consumer.ConsumeAsync(subscription, new Envelope("173", TOPIC, "173",
            new Dictionary<string, string> { ["tenant"] = "5" }), token);
    }

    private static async Task<List<string>> KeysAsync(FanOutHost host, CancellationToken token) =>
        [.. await host.Database.QueryAsync("""SELECT "DedupKey" FROM jobs."BackgroundJobs" WHERE "JobType" = 'PlanDelivery'""",
            row => row.GetString(0), token)];

    internal sealed record DeliveryPayload(string Key) : IBackgroundJobPayload
    {
        public static string JobType => "PlanDelivery";
    }

    internal sealed class Recipients(params string[] initial)
    {
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;
        internal bool Race { get; init; }
        internal string[] Current { get; set; } = initial;
        internal int Reads => _reads;

        internal async Task<string[]> ReadAsync(CancellationToken token)
        {
            var index = Interlocked.Increment(ref _reads);
            if (!Race)
            {
                return Current;
            }
            if (index == 2)
            {
                _both.TrySetResult();
            }
            await _both.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            return [index == 1 ? "A" : "B"];
        }
    }

    internal sealed class Expander(Recipients recipients) : IOutboxSubscriberExpander<DeliveryPayload>, IOutboxRecipientReplay<DeliveryPayload>
    {
        public DeliveryPayload Restore(IOutboxMessage message, JobScope scope, string subscriberKey) => new(subscriberKey);
        public async Task<IReadOnlyList<OutboxSubscriber<DeliveryPayload>>> ExpandAsync(IOutboxMessage message, long tenantId, CancellationToken token) =>
            (await recipients.ReadAsync(token)).Select(key => new OutboxSubscriber<DeliveryPayload>(key, new(key))).ToArray();
    }
}
