using Endatix.Messaging.RabbitMQ;
using RabbitMQ.Client;

namespace Endatix.Messaging.Tests;

[Collection(nameof(RabbitMqFixture))]
public sealed class RabbitMqConsumerTests(RabbitMqFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly Subscription _queue = new($"worker-{Guid.NewGuid():N}", ["signal"], 1, TimeSpan.FromMilliseconds(200));
    private static readonly Envelope _signal = new("42", "signal", "42", new Dictionary<string, string>());

    [Fact]
    public async Task Consume_OneFreeSlot_WaitsForSettlementBeforeTakingAnother()
    {
        // Arrange
        await using var relay = new RabbitMqTransport(fixture.Endpoint, management: fixture.Management);
        await relay.DeclareAsync([_queue with { HandlerDeadline = default }], Token);
        await using var worker = new RabbitMqTransport(fixture.Endpoint);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = await worker.ConsumeAsync(new(_queue.Queue, 1), async (message, token) =>
        {
            (message.MessageId == "42" ? first : second).TrySetResult();
            await release.Task.WaitAsync(token);
            return Outcome.Ack;
        }, Token);

        // Act
        await relay.PublishAsync(_signal, Token);
        await relay.PublishAsync(_signal with { MessageId = "43" }, Token);
        await first.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

        // Assert against the broker: pending must remain ready, not buffered at the worker.
        await using var connection = await new ConnectionFactory { Uri = fixture.Endpoint }.CreateConnectionAsync(Token);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Token);
        Assert.Equal(1u, await channel.MessageCountAsync(_queue.Queue, Token));
        release.SetResult();
        await second.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
    }

    [Fact]
    public async Task Consume_BrokerCancelsConsumer_ResubscribesWhenQueueReturns()
    {
        // Arrange
        await using var relay = new RabbitMqTransport(fixture.Endpoint, management: fixture.Management);
        await relay.DeclareAsync([_queue], Token);
        await using var worker = new RabbitMqTransport(fixture.Endpoint);
        var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = await worker.ConsumeAsync(new(_queue.Queue, 1), (message, _) =>
        {
            seen.TrySetResult(message.MessageId);
            return Task.FromResult(Outcome.Ack);
        }, Token);
        await using var connection = await new ConnectionFactory { Uri = fixture.Endpoint }.CreateConnectionAsync(Token);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Token);

        // Act
        await channel.QueueDeleteAsync(_queue.Queue, cancellationToken: Token);
        await relay.DeclareAsync([_queue], Token);
        await relay.PublishAsync(_signal, Token);

        // Assert
        Assert.Equal(_signal.MessageId, await seen.Task.WaitAsync(TimeSpan.FromSeconds(10), Token));
    }

    [Fact]
    public async Task Consume_HandlerMissesDeadline_CancelsAndCountsRedelivery()
    {
        // Arrange
        await using var relay = new RabbitMqTransport(fixture.Endpoint, management: fixture.Management);
        await relay.DeclareAsync([_queue], Token);
        var registry = Substitute.For<IMessageTopology>();
        registry.All.Returns([_queue]);
        await using var worker = new RabbitMqTransport(fixture.Endpoint, registry);
        var retried = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = await worker.ConsumeAsync(new(_queue.Queue, 1), async (message, deadline) =>
        {
            if (message.DeliveryCount == 0)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, deadline);
            }

            retried.TrySetResult(message.DeliveryCount);
            return Outcome.Ack;
        }, Token);

        // Act
        await relay.PublishAsync(_signal, Token);

        // Assert
        Assert.Equal(1, await retried.Task.WaitAsync(TimeSpan.FromSeconds(5), Token));
    }

    [Fact]
    public async Task Consume_CancellationCallbackStalls_RejectsBeforeCallbackFinishes()
    {
        // Arrange
        await using var relay = new RabbitMqTransport(fixture.Endpoint, management: fixture.Management);
        await relay.DeclareAsync([_queue], Token);
        var callback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var retry = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = await relay.ConsumeAsync(new(_queue.Queue, 1), async (message, deadline) =>
        {
            if (message.DeliveryCount == 0)
            {
                var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var subscription = deadline.Register(() =>
                {
                    callback.TrySetResult();
                    release.Wait(TimeSpan.FromSeconds(10), Token);
                    finish.TrySetException(new InvalidOperationException("Late handler failure."));
                });
                await finish.Task;
            }
            retry.TrySetResult(message.DeliveryCount);
            return Outcome.Ack;
        }, Token);

        // Act / Assert
        try
        {
            await relay.PublishAsync(_signal, Token);
            await callback.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal(1, await retry.Task.WaitAsync(TimeSpan.FromSeconds(3), Token));
        }
        finally
        {
            release.Set();
        }
    }
}
