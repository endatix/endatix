using System.Diagnostics;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using static Endatix.IntegrationTests.Infrastructure.BrokerDelivery.BrokerDeliveryHost;

namespace Endatix.IntegrationTests.Infrastructure.BrokerDelivery;

/// <summary>
/// The relay and a broker that goes away: it claims nothing while the broker cannot publish, and a batch it claimed
/// before comes back inside its lease. On the in-memory broker, which a test can take down at a set moment.
/// </summary>
[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class BrokerOutboxLeaseTests(DbIntegrationFixture fixture)
{
    private const int LEASE_SECONDS = 6;
    private const int BATCH_SIZE = 50;

    private readonly InMemoryBroker _broker = new();

    [Fact]
    public async Task Broker_lost_mid_batch_hands_the_whole_batch_back_inside_its_lease()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await _broker.ResetQueuesAsync([FIRST_QUEUE, SECOND_QUEUE], ct);
        await using var host = await fixture.StartBrokerHostAsync(new(_broker, new Dictionary<string, string?>
        {
            ["Endatix:Outbox:LeaseSeconds"] = $"{LEASE_SECONDS}",
            ["Endatix:Outbox:BatchSize"] = $"{BATCH_SIZE}",
        }), ct);
        await host.InsertRowsAsync(Enumerable.Range(1001, BATCH_SIZE).Select(id => (long)id), BODY, ct);
        _broker.GoDownOnNextPublish();

        // Act
        host.StartRelay();
        await _broker.WentDown.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        var sinceTheClaim = Stopwatch.StartNew();
        var handedBack = await JobsTestWait.UntilAsync(
            async () => (await host.ReadRowsAsync(ct)).All(row => !row.Locked && row.Attempts == 1),
            TimeSpan.FromSeconds(LEASE_SECONDS * 2),
            ct);
        sinceTheClaim.Stop();

        // Assert
        handedBack.Should().BeTrue();
        sinceTheClaim.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(LEASE_SECONDS));
        (await host.ReadRowsAsync(ct)).Should().HaveCount(BATCH_SIZE).And.OnlyContain(row => row.Status == PENDING);
        _broker.UnconfirmedPublishes.Should().BeLessThanOrEqualTo(2, "only the first row's queues were tried");
    }

    [Fact]
    public async Task Broker_unavailable_relay_claims_nothing_until_it_is_back()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await _broker.ResetQueuesAsync([FIRST_QUEUE, SECOND_QUEUE], ct);
        await using var host = await fixture.StartBrokerHostAsync(new(_broker, new Dictionary<string, string?>()), ct);
        await host.InsertRowsAsync([1101], BODY, ct);
        _broker.TakeDown();
        var background = BackgroundWork.Of(host.Services);
        host.StartRelay();
        var checksBefore = background.RelayChecks;
        await JobsTestWait.UntilAsync(() => Task.FromResult(background.RelayChecks >= checksBefore + 5), TimeSpan.FromSeconds(30), ct);
        var (status, attempts, lockedBy) = await host.ReadMessageAsync(1101, ct);

        // Act
        _broker.BringBack();
        var sent = await host.WaitForMessageAsync(1101, row => row.Status == SENT, ct);

        // Assert
        (status, attempts, lockedBy).Should().Be((PENDING, 0, (string?)null), "the relay claimed nothing while the broker was down");
        sent.Should().BeTrue();
        (await host.ReadMessageAsync(1101, ct)).Attempts.Should().Be(0);
        _broker.UnconfirmedPublishes.Should().Be(0);
    }
}
