namespace Endatix.Messaging.RabbitMQ;

/// <summary>The free slots of one subscription, from the start until it is disposed.</summary>
internal sealed class RunningConsumer : IAsyncDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Task> _slots = [];
    private readonly Lazy<Task> _stopped;
    private readonly int _freeSlots;

    internal RunningConsumer(int freeSlots, Action<RunningConsumer> onStopped)
    {
        _freeSlots = freeSlots;
        _stopped = new(() => StopAsync(onStopped));
    }

    /// <summary>Opens every slot's subscription before it returns.</summary>
    internal async Task StartAsync(QueueSubscriber subscriber, HandlerCaller handler, CancellationToken cancellationToken)
    {
        for (var i = 0; i < _freeSlots; i++)
        {
            var reader = await subscriber.OpenAsync(cancellationToken);
            _slots.Add(new FreeSlot(subscriber, handler, _stopping.Token).RunAsync(reader));
        }
    }

    public ValueTask DisposeAsync() => new(_stopped.Value);

    private async Task StopAsync(Action<RunningConsumer> onStopped)
    {
        await _stopping.CancelAsync();
        await Task.WhenAll(_slots);
        _stopping.Dispose();
        onStopped(this);
    }
}
