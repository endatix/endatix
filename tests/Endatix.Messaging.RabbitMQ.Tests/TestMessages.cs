using System.Text.Json;
using System.Threading.Channels;
using RabbitMQ.Client;

namespace Endatix.Messaging.RabbitMQ.Tests;

internal static class TestMessages
{
    internal static TimeSpan Patience { get; } = TimeSpan.FromSeconds(30);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    internal static string NewQueue() => $"queue-{Guid.NewGuid():N}";

    internal static CloudEvent Message(string id) => new() { Id = id, Source = "/endatix/tests", Type = "tested" };

    internal static byte[] Body(string id) => JsonSerializer.SerializeToUtf8Bytes(Message(id));

    /// <summary>Creates a queue the way its owner does with the product.</summary>
    internal static async Task<string> DeclareAsync(this RabbitMqTestTransport transport, int deliveryLimit = 2)
    {
        var queue = NewQueue();
        await transport.EnsureAsync(new QueueDefinition(queue, deliveryLimit), Cancellation);
        return queue;
    }

    internal static async Task PublishIdsAsync(this RabbitMqTestTransport transport, string queue, params string[] ids)
    {
        foreach (var id in ids)
        {
            await transport.PublishAsync(queue, Message(id), Cancellation);
        }
    }

    /// <summary>Takes one message off a queue without the product, once there is one.</summary>
    internal static async Task<BasicGetResult> TakeAsync(this RabbitMqTestTransport transport, string queue)
    {
        var channel = await transport.OwnerAsync();
        BasicGetResult? message = null;
        await UntilAsync(async () => (message = await channel.BasicGetAsync(queue, autoAck: true, Cancellation)) is not null);
        return message!;
    }

    internal static async Task<uint> WaitingAsync(this RabbitMqTestTransport transport, string queue) =>
        await (await transport.OwnerAsync()).MessageCountAsync(queue, Cancellation);

    internal static async Task UntilAsync(Func<Task<bool>> condition)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        patience.CancelAfter(Patience);
        while (!await condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), patience.Token);
        }
    }
}

/// <summary>Hands each delivery to the test. The handler answers once the test releases it.</summary>
internal sealed class HeldHandler
{
    private readonly Channel<Delivery> _received = Channel.CreateUnbounded<Delivery>();

    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal async Task<Outcome> HandleAsync(Delivery delivery, CancellationToken cancellationToken)
    {
        await _received.Writer.WriteAsync(delivery, CancellationToken.None);
        await Release.Task.WaitAsync(cancellationToken);
        return Outcome.Done;
    }

    internal async Task<Delivery> NextAsync() => await _received.Reader.ReadAsync(TestContext.Current.CancellationToken)
        .AsTask().WaitAsync(TestMessages.Patience, TestContext.Current.CancellationToken);

    internal async Task<Delivery[]> NextAsync(int count)
    {
        var deliveries = new Delivery[count];
        for (var i = 0; i < count; i++)
        {
            deliveries[i] = await NextAsync();
        }
        return deliveries;
    }
}
