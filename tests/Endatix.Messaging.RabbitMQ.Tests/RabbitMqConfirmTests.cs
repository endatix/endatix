using Endatix.Messaging.RabbitMQ;
using RabbitMQ.Client;

namespace Endatix.Messaging.Tests;

[Collection(nameof(RabbitMqFixture))]
public sealed class RabbitMqConfirmTests(RabbitMqFixture fixture)
{
    [Fact]
    public async Task Publish_BrokerWithholdsConfirm_PublishTerminatesWithoutCallerCancellation()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        await using var relay = new RabbitMqTransport(fixture.Endpoint, management: fixture.Management);
        await relay.DeclareAsync([new("blocked-confirm", ["blocked-confirm"])], token);
        var message = new Envelope("1", "blocked-confirm", "1", new Dictionary<string, string>());
        await relay.PublishAsync(message, token);
        await SetMemoryLimitAsync("0.000001", token);
        try
        {
            // Act / Assert: the broker stops reading publishing connections during a memory alarm.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                relay.PublishAsync(message, token).WaitAsync(TimeSpan.FromSeconds(12), token));
        }
        finally
        {
            await SetMemoryLimitAsync("0.6", token);
        }
    }

    private async Task SetMemoryLimitAsync(string fraction, CancellationToken token)
    {
        var result = await fixture.Broker.ExecAsync(["rabbitmqctl", "set_vm_memory_high_watermark", fraction], token);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task Publish_WaitingWhenVerificationFails_DoesNotSend()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        var queue = new Subscription("admission", ["admission"]);
        var waiting = new Subscription("admission.waiting", ["admission.waiting"]);
        await using var relay = new RabbitMqTransport(fixture.Endpoint, management: fixture.Management);
        await relay.DeclareAsync([queue, waiting], token);
        var message = new Envelope("1", "admission", "1", new Dictionary<string, string>());
        await relay.PublishAsync(message, token);
        await SetMemoryLimitAsync("0.000001", token);
        using var firstToken = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            // Act: the first call owns the publisher; the second is queued at admission.
            var first = relay.PublishAsync(message, firstToken.Token);
            var queued = relay.PublishAsync(message with { Topic = waiting.Queue }, token);
            Assert.False(first.IsCompleted);
            Assert.False(queued.IsCompleted);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => relay.DeclareAsync([queue], new CancellationToken(true)));
            await firstToken.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);

            // Assert
            await Assert.ThrowsAsync<InvalidOperationException>(() => queued.WaitAsync(TimeSpan.FromSeconds(2), token));
        }
        finally
        {
            await SetMemoryLimitAsync("0.6", token);
        }

        await relay.DeclareAsync([queue, waiting], token);
        await relay.PublishAsync(message, token);
        await using var observer = await new ConnectionFactory { Uri = fixture.Endpoint }.CreateConnectionAsync(token);
        await using var channel = await observer.CreateChannelAsync(cancellationToken: token);
        Assert.Equal(0u, await channel.MessageCountAsync(waiting.Queue, token));
    }
}
