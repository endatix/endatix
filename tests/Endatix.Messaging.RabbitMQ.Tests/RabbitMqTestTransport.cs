using Endatix.Messaging.Tests;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Endatix.Messaging.RabbitMQ.Tests;

/// <summary>The product's receiving side, with the queue setup and publishing that belong to the relay.</summary>
internal sealed class RabbitMqTestTransport(RabbitMqFixture fixture, ServiceProvider product) : ITestTransport
{
    private const string EXCHANGE = "tests";
    private readonly IMessageConsumer _consumer = product.GetRequiredService<IMessageConsumer>();
    private readonly IDeadLetterAdmin _deadLetters = product.GetRequiredService<IDeadLetterAdmin>();
    private IConnection? _connection;
    private IChannel? _channel;

    /// <summary>The settings a work queue needs before the product reads it.</summary>
    internal static Dictionary<string, object?> WorkQueueArguments(string queue, int deliveryLimit) => new()
    {
        ["x-queue-type"] = "quorum",
        ["x-delivery-limit"] = deliveryLimit,
        ["x-overflow"] = "reject-publish",
        ["x-dead-letter-exchange"] = "",
        ["x-dead-letter-routing-key"] = $"{queue}.dlq",
        ["x-dead-letter-strategy"] = "at-least-once"
    };

    /// <summary>The settings a dead-letter queue needs.</summary>
    internal static Dictionary<string, object?> DeadLetterArguments() => new()
    {
        ["x-queue-type"] = "quorum",
        ["x-delivery-limit"] = -1,
        ["x-overflow"] = "reject-publish"
    };

    public async Task DeclareAsync(IReadOnlyList<TestQueue> queues, CancellationToken cancellationToken)
    {
        foreach (var queue in queues)
        {
            await DeclareAsync(queue.Name, WorkQueueArguments(queue.Name, queue.DeliveryLimit), DeadLetterArguments());
            var channel = await OwnerAsync();
            foreach (var topic in queue.Topics)
            {
                await channel.QueueBindAsync(queue.Name, EXCHANGE, topic, cancellationToken: cancellationToken);
            }
        }
    }

    /// <summary>Creates a work queue and its dead-letter queue with exactly these arguments.</summary>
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

    public Task PublishAsync(string topic, ReadOnlyMemory<byte> body, CancellationToken cancellationToken) =>
        PublishAsync(new PublicationAddress(ExchangeType.Direct, EXCHANGE, topic), new BasicProperties(), body);

    /// <summary>Publishes straight to one queue.</summary>
    internal Task PublishToQueueAsync(string queue, BasicProperties properties, ReadOnlyMemory<byte> body) =>
        PublishAsync(new PublicationAddress(ExchangeType.Direct, "", queue), properties, body);

    private async Task PublishAsync(PublicationAddress address, BasicProperties properties, ReadOnlyMemory<byte> body)
    {
        var channel = await OwnerAsync();
        try
        {
            await channel.BasicPublishAsync(address.ExchangeName, address.RoutingKey, mandatory: true, properties, body, TestContext.Current.CancellationToken);
        }
        catch (PublishReturnException)
        {
            throw new UnroutableMessageException(address.RoutingKey);
        }
    }

    /// <summary>A channel of the user who owns the queues. It confirms every publish.</summary>
    internal async Task<IChannel> OwnerAsync()
    {
        if (_channel is not { IsOpen: true })
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            _connection ??= await fixture.ConnectAsOwnerAsync();
            _channel = await _connection.CreateChannelAsync(new(true, true), cancellationToken);
            await _channel.ExchangeDeclareAsync(EXCHANGE, ExchangeType.Direct, durable: true, cancellationToken: cancellationToken);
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
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }
    }
}
