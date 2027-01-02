using System.Text.Json;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using static Endatix.IntegrationTests.Infrastructure.BrokerDelivery.BrokerDeliveryHost;

namespace Endatix.IntegrationTests.Infrastructure.BrokerDelivery;

/// <summary>
/// The relay delivering through a broker, the same tests on each transport: every subscriber's queue gets the row's
/// event, and the row is sent only once all of them confirmed. Each test runs a web host on a database of its own.
/// </summary>
public abstract class BrokerOutboxDeliveryTests(DbIntegrationFixture fixture, ITestBroker broker)
{
    private static readonly Dictionary<string, string?> _fastRetries = new()
    {
        ["Endatix:Outbox:BackoffBaseSeconds"] = "1",
        ["Endatix:Outbox:BackoffCapSeconds"] = "1",
    };

    [Fact]
    public async Task Row_with_a_body_reaches_every_subscriber_queue_as_its_cloud_event_and_is_sent()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await broker.ResetQueuesAsync([FIRST_QUEUE, SECOND_QUEUE], ct);
        await using var host = await fixture.StartBrokerHostAsync(new(broker, _fastRetries), ct);
        await host.InsertRowsAsync([501], BODY, ct);

        // Act
        host.StartRelay();
        var sent = await host.WaitForMessageAsync(501, row => row.Status == SENT, ct);

        // Assert
        sent.Should().BeTrue();
        foreach (var queue in new[] { FIRST_QUEUE, SECOND_QUEUE })
        {
            var message = (await broker.TakeAllAsync(queue, ct)).Should().ContainSingle().Subject;
            (message.Id, message.Type, message.TenantId, message.DataVersion).Should().Be(("501", EVENT_TYPE, "5", 1));
            JsonSerializer.Serialize(message.Data).Should().Be(BODY);
        }
    }

    [Fact]
    public async Task Missing_queue_keeps_the_row_until_it_confirms_without_holding_back_the_other_queue()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await broker.ResetQueuesAsync([FIRST_QUEUE], ct);
        await using var host = await fixture.StartBrokerHostAsync(new(broker, _fastRetries), ct);
        await host.InsertRowsAsync([502], BODY, ct);
        host.StartRelay();
        var retried = await host.WaitForMessageAsync(502, row => row.Attempts >= 1, ct);
        var (statusWhileMissing, _, _) = await host.ReadMessageAsync(502, ct);
        var reachedTheOther = await broker.TakeAllAsync(FIRST_QUEUE, ct);

        // Act
        await broker.CreateQueueAsync(SECOND_QUEUE, ct);
        var sent = await host.WaitForMessageAsync(502, row => row.Status == SENT, ct);

        // Assert
        retried.Should().BeTrue();
        statusWhileMissing.Should().Be(PENDING);
        reachedTheOther.Should().NotBeEmpty().And.OnlyContain(message => message.Id == "502");
        sent.Should().BeTrue();
        (await broker.TakeAllAsync(SECOND_QUEUE, ct)).Should().ContainSingle().Which.Id.Should().Be("502");
    }

    [Fact]
    public async Task Row_without_a_body_fails_on_its_first_attempt_and_reaches_no_queue()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await broker.ResetQueuesAsync([FIRST_QUEUE, SECOND_QUEUE], ct);
        await using var host = await fixture.StartBrokerHostAsync(new(broker, _fastRetries), ct);
        await host.InsertRowsAsync([503], body: null, ct);

        // Act
        host.StartRelay();
        var failed = await host.WaitForMessageAsync(503, row => row.Status == FAILED, ct);

        // Assert
        failed.Should().BeTrue();
        (await host.ReadMessageAsync(503, ct)).Attempts.Should().Be(1);
        (await broker.TakeAllAsync(FIRST_QUEUE, ct)).Should().BeEmpty();
        (await broker.TakeAllAsync(SECOND_QUEUE, ct)).Should().BeEmpty();
        host.Logs.Entries.Should().Contain(log => log.Message.Contains("Outbox message 503 (probe.happened) has no message body"));
    }
}

[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class InMemoryBrokerOutboxDeliveryTests(DbIntegrationFixture fixture)
    : BrokerOutboxDeliveryTests(fixture, new InMemoryBroker());

[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class RabbitMqBrokerOutboxDeliveryTests(DbIntegrationFixture fixture, RabbitMqBroker broker)
    : BrokerOutboxDeliveryTests(fixture, broker), IClassFixture<RabbitMqBroker>;
