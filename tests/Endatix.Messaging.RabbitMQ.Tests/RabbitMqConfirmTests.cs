using Endatix.Messaging.RabbitMQ;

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
}
