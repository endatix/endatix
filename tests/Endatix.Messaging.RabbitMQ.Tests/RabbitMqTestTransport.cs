using Endatix.Messaging.Tests;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Endatix.Messaging.RabbitMQ.Tests;

/// <summary>
/// The product as two hosts use it: the queues' owner, who may create them, sets them up, and a worker without that right
/// publishes and receives.
/// </summary>
internal sealed class RabbitMqTestTransport(RabbitMqFixture fixture, ServiceProvider product, ServiceProvider owner) : ITestTransport
{
    private readonly IMessagePublisher _publisher = product.GetRequiredService<IMessagePublisher>();
    private readonly IMessageConsumer _consumer = product.GetRequiredService<IMessageConsumer>();
    private readonly IDeadLetterAdmin _deadLetters = product.GetRequiredService<IDeadLetterAdmin>();
    private readonly IQueueSetup _queues = owner.GetRequiredService<IQueueSetup>();
    private IConnection? _connection;
    private IChannel? _channel;

    internal ServiceProvider Product => product;

    /// <summary>The arguments the product declares a work queue with.</summary>
    internal static Dictionary<string, object?> WorkQueueArguments(string queue, int deliveryLimit) =>
        QueueShape.WorkQueue(queue).Arguments(deliveryLimit);

    /// <summary>The arguments the product declares a dead-letter queue with.</summary>
    internal static Dictionary<string, object?> DeadLetterArguments() => QueueShape.DeadLetters.Arguments(deliveryLimit: 0);

    public Task EnsureAsync(QueueDefinition queue, CancellationToken cancellationToken) => _queues.EnsureAsync(queue, cancellationToken);

    /// <summary>Creates a work queue and its dead-letter queue with exactly these arguments, bypassing the product.</summary>
    internal async Task DeclareAsync(string queue, Dictionary<string, object?> arguments, Dictionary<string, object?>? deadLetterArguments)
    {
        var channel = await OwnerAsync();
        if (deadLetterArguments is not null)
        {
            await channel.QueueDeclareAsync($"{queue}.dlq", true, false, false, deadLetterArguments,
                cancellationToken: TestContext.Current.CancellationToken);
        }
        await channel.QueueDeclareAsync(queue, true, false, false, arguments, cancellationToken: TestContext.Current.CancellationToken);
    }

    public bool CanPublish => _publisher.CanPublish;

    public Task PublishAsync(string queue, CloudEvent message, CancellationToken cancellationToken) =>
        _publisher.PublishAsync(queue, message, cancellationToken);

    public Task PublishRawAsync(string queue, ReadOnlyMemory<byte> body, CancellationToken cancellationToken) =>
        PublishToQueueAsync(queue, new BasicProperties(), body);

    /// <summary>Publishes straight to one queue as its owner.</summary>
    internal async Task PublishToQueueAsync(string queue, BasicProperties properties, ReadOnlyMemory<byte> body)
    {
        var channel = await OwnerAsync();
        try
        {
            await channel.BasicPublishAsync("", queue, mandatory: true, properties, body, TestContext.Current.CancellationToken);
        }
        catch (PublishReturnException exception)
        {
            throw new MessageNotConfirmedException($"The queue '{queue}' does not exist.", exception);
        }
    }

    /// <summary>A channel of the user who owns the queues. It confirms every publish.</summary>
    internal async Task<IChannel> OwnerAsync()
    {
        if (_channel is not { IsOpen: true })
        {
            _connection ??= await fixture.ConnectAsOwnerAsync();
            _channel = await _connection.CreateChannelAsync(new(true, true), TestContext.Current.CancellationToken);
        }
        return _channel;
    }

    public Task<IAsyncDisposable> ConsumeAsync(Subscription subscription, Func<Delivery, CancellationToken, Task<Outcome>> handler,
        CancellationToken cancellationToken) => _consumer.ConsumeAsync(subscription, handler, cancellationToken);

    public Task<int> CountAsync(string queue, CancellationToken cancellationToken) => _deadLetters.CountAsync(queue, cancellationToken);

    public Task<int> RedriveAsync(string queue, CancellationToken cancellationToken) => _deadLetters.RedriveAsync(queue, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await product.DisposeAsync();
        await owner.DisposeAsync();
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }
    }
}
