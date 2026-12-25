using System.Threading.Channels;
using RabbitMQ.Client;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>A message as RabbitMQ delivered it, valid only on the reader it came from.</summary>
internal sealed record QueuedMessage(ulong Tag, int DeliveryCount, byte[] Body);

/// <summary>
/// One subscription on a channel of its own, which holds at most one unsettled message. It is never reused: after a stop
/// or a loss, the next one opens a new channel, so a late answer cannot settle another delivery.
/// </summary>
internal sealed class QueueReader : AsyncDefaultBasicConsumer, IAsyncDisposable
{
    /// <summary>
    /// How long a stop waits for the broker's answer. The client's own limit is 20 seconds for each call, whatever token
    /// it gets, which would use up a host's shutdown time.
    /// </summary>
    internal static TimeSpan StopPatience { get; } = TimeSpan.FromSeconds(5);

    private readonly Channel<QueuedMessage> _messages = System.Threading.Channels.Channel.CreateUnbounded<QueuedMessage>();
    private readonly Lazy<Task> _stopping;
    private string _consumerTag = "";
    private bool _isUnresponsive;

    private QueueReader(IChannel channel) : base(channel) => _stopping = new(CancelAsync);

    /// <summary>The messages, until the reader is stopped, the broker cancels it or the connection is lost.</summary>
    internal IAsyncEnumerable<QueuedMessage> Messages => _messages.Reader.ReadAllAsync(CancellationToken.None);

    internal static async Task<QueueReader> OpenAsync(IChannel channel, string queue, CancellationToken cancellationToken)
    {
        var reader = new QueueReader(channel);
        try
        {
            await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false, cancellationToken);
            // Not cancellable: giving up on a subscription the broker already has would return its message as a failed delivery.
            reader._consumerTag = await channel.BasicConsumeAsync(queue, autoAck: false, reader, CancellationToken.None);
            return reader;
        }
        catch
        {
            await reader.DisposeAsync();
            throw;
        }
    }

    /// <summary>Takes no new messages. One that is already here still comes out of <see cref="Messages"/>. Never throws.</summary>
    internal Task StopAsync() => _stopping.Value;

    /// <summary>Removes the message from the queue.</summary>
    internal Task AcknowledgeAsync(QueuedMessage message) => SettleAsync(() => Channel.BasicAckAsync(message.Tag, multiple: false));

    /// <summary>Moves the message to the dead letters.</summary>
    internal Task GiveUpAsync(QueuedMessage message) => SettleAsync(() => Channel.BasicRejectAsync(message.Tag, requeue: false));

    /// <summary>Puts the message back as a failed delivery, which counts towards the delivery limit.</summary>
    internal Task FailAsync(QueuedMessage message) => SettleAsync(() => Channel.BasicRejectAsync(message.Tag, requeue: true));

    /// <summary>Puts the message back unhandled. RabbitMQ counts a reject towards the delivery limit, but not a nack.</summary>
    internal Task ReturnAsync(QueuedMessage message) =>
        SettleAsync(() => Channel.BasicNackAsync(message.Tag, multiple: false, requeue: true));

    private async Task SettleAsync(Func<ValueTask> settle)
    {
        try
        {
            await settle();
        }
        catch (Exception)
        {
            // Mostly a channel that is gone, and then the broker has taken the message back already. In any other case
            // stopping leads to the channel being closed, which gives it back too.
            await StopAsync();
        }
    }

    private async Task CancelAsync()
    {
        try
        {
            await Channel.BasicCancelAsync(_consumerTag).WaitAsync(StopPatience);
        }
        catch (Exception)
        {
            _isUnresponsive = true;
            _messages.Writer.TryComplete();
        }
    }

    /// <inheritdoc/>
    public override async Task HandleBasicDeliverAsync(string consumerTag, ulong deliveryTag, bool redelivered, string exchange,
        string routingKey, IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default)
    {
        var deliveryCount = properties.Headers?.TryGetValue("x-delivery-count", out var value) == true && value is long count ? (int)count : 0;
        // The client reuses the body's memory after this call.
        await _messages.Writer.WriteAsync(new(deliveryTag, deliveryCount, body.ToArray()), cancellationToken);
    }

    /// <summary>Called for a cancel by either side and for a lost channel, after every delivery that came before.</summary>
    protected override Task OnCancelAsync(string[] consumerTags, CancellationToken cancellationToken = default)
    {
        _messages.Writer.TryComplete();
        return base.OnCancelAsync(consumerTags, cancellationToken);
    }

    /// <summary>Closes the channel, or leaves that to the background when the broker does not answer. Never throws.</summary>
    public async ValueTask DisposeAsync() => await CloseAsync().WaitAsync(_isUnresponsive ? TimeSpan.Zero : StopPatience)
        .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private async Task CloseAsync()
    {
        try
        {
            await Channel.DisposeAsync();
        }
        catch (Exception)
        {
            // The client throws when the connection drops while the broker closes the channel. The channel is gone either way.
        }
    }
}
