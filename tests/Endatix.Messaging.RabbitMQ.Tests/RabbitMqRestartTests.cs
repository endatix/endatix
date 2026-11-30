using Endatix.Messaging.RabbitMQ;

namespace Endatix.Messaging.Tests;

[Collection(nameof(RabbitMqFixture))]
public sealed class RabbitMqRestartTests(RabbitMqFixture fixture)
{
    [Fact]
    public async Task Publish_BrokerContainerRestarts_ConfirmedMessageRemainsAvailable()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        var queue = new Subscription($"restart-{Guid.NewGuid():N}", ["restart"]);
        var eventId = Guid.NewGuid().ToString();
        await using (var relay = new RabbitMqTransport(fixture.Endpoint, management: fixture.Management))
        {
            await relay.DeclareAsync([queue], token);
            await relay.PublishAsync(new(eventId, "restart", eventId, new Dictionary<string, string>()), token);
        }

        // Act
        await fixture.Broker.StopAsync(token);
        await fixture.InitializeAsync();
        await using var worker = new RabbitMqTransport(fixture.Endpoint);
        var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = await worker.ConsumeAsync(new(queue.Queue, 1), (delivery, _) =>
        {
            seen.TrySetResult(delivery.MessageId);
            return Task.FromResult(Outcome.Ack);
        }, token);

        // Assert
        Assert.Equal(eventId, await seen.Task.WaitAsync(TimeSpan.FromSeconds(15), token));
    }
}
