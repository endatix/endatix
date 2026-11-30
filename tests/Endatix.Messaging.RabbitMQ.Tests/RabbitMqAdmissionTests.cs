using Endatix.Messaging.RabbitMQ;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Endatix.Messaging.Tests;

[Collection(nameof(RabbitMqFixture))]
public sealed class RabbitMqAdmissionTests(RabbitMqFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly Envelope _message = new("42", "admission.cancelled", "42", new Dictionary<string, string>());
    private int _invocations;

    private Task<Outcome> HandleAsync(Envelope message, CancellationToken token)
    {
        Interlocked.Increment(ref _invocations);
        return Task.FromResult(Outcome.Ack);
    }

    [Fact]
    public async Task StartHandler_RegistrationCancelledAfterQueueing_DoesNotInvokeHandler()
    {
        // Arrange: pause queued work immediately before the worker admits a handler.
        var dispatch = new DeliveryHandler(HandleAsync, TimeSpan.FromSeconds(10));
        using var registration = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task StartAsync()
        {
            await release.Task.WaitAsync(Token);
            await dispatch.StartHandlerAsync(_message, registration.Token, Token);
        }
        var queued = StartAsync();

        // Act
        await registration.CancelAsync();
        release.SetResult();
        var result = await Record.ExceptionAsync(() => queued);

        // Assert
        Assert.Equal(0, _invocations);
        Assert.IsType<OperationCanceledException>(result, exactMatch: false);
    }

    [Fact]
    public async Task Handle_RegistrationAlreadyCancelled_LeavesDeliveryForAnotherConsumer()
    {
        // Arrange
        var queue = new Subscription($"cancelled-{Guid.NewGuid():N}", [_message.Topic]);
        await using var relay = new RabbitMqTransport(fixture.Endpoint, management: fixture.Management);
        await relay.DeclareAsync([queue], Token);
        await relay.PublishAsync(_message, Token);
        await using var broker = await new ConnectionFactory { Uri = fixture.Endpoint }.CreateConnectionAsync(Token);
        var dispatch = new DeliveryHandler(HandleAsync, TimeSpan.FromSeconds(10));

        // Act: dispatch the real unacknowledged delivery after its registration has stopped.
        await using (var channel = await broker.CreateChannelAsync(cancellationToken: Token))
        {
            var held = await channel.BasicGetAsync(queue.Queue, false, Token);
            Assert.NotNull(held);
            var delivery = new BasicDeliverEventArgs("worker", held.DeliveryTag, held.Redelivered, held.Exchange,
                held.RoutingKey, held.BasicProperties, held.Body, Token);
            await dispatch.HandleAsync(channel, delivery, new CancellationToken(true));
        }

        // Assert
        var seen = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var replacement = await relay.ConsumeAsync(new(queue.Queue, 1), (message, _) =>
        {
            seen.TrySetResult(message);
            return Task.FromResult(Outcome.Ack);
        }, Token);
        var recovered = await seen.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(_message.MessageId, recovered.MessageId);
        Assert.True(recovered.DeliveryCount > 0);
        Assert.Equal(0, _invocations);
    }
}
