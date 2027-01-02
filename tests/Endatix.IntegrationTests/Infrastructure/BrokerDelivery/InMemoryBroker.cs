using System.Collections.Concurrent;
using System.Text.Json;
using Endatix.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.Infrastructure.BrokerDelivery;

/// <summary>
/// A broker in the test process. Each event goes through its JSON form, as on the wire. A test can take the broker down:
/// <see cref="CanPublish"/> turns false, and a publish then confirms nothing until its token is cancelled.
/// </summary>
public sealed class InMemoryBroker : ITestBroker, IMessagePublisher
{
    private readonly ConcurrentDictionary<string, ConcurrentQueue<byte[]>> _queues = new();
    private volatile bool _down;
    private volatile bool _goesDownOnPublish;

    public IReadOnlyDictionary<string, string?> Settings { get; } = new Dictionary<string, string?>();

    public bool CanPublish => !_down;

    /// <summary>How many publishes the broker took while down, each left waiting for a confirmation.</summary>
    public int UnconfirmedPublishes => _unconfirmed;

    private int _unconfirmed;

    /// <summary>Completes when the first publish the broker takes while down has started.</summary>
    public TaskCompletionSource WentDown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Register(IServiceCollection services) => services.AddSingleton<IMessagePublisher>(this);

    public void TakeDown() => _down = true;

    public void BringBack() => _down = false;

    /// <summary>The next publish takes the broker down, and waits for a confirmation that never comes.</summary>
    public void GoDownOnNextPublish() => _goesDownOnPublish = true;

    public Task ResetQueuesAsync(IReadOnlyCollection<string> queues, CancellationToken cancellationToken)
    {
        _queues.Clear();
        foreach (var queue in queues)
        {
            _queues[queue] = new();
        }

        return Task.CompletedTask;
    }

    public Task CreateQueueAsync(string queue, CancellationToken cancellationToken)
    {
        _queues[queue] = new();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<CloudEvent>> TakeAllAsync(string queue, CancellationToken cancellationToken)
    {
        List<CloudEvent> events = [];
        while (_queues[queue].TryDequeue(out var body))
        {
            events.Add(CloudEvent.Read(body));
        }

        return Task.FromResult<IReadOnlyList<CloudEvent>>(events);
    }

    public async Task PublishAsync(string queue, CloudEvent message, CancellationToken cancellationToken)
    {
        if (_goesDownOnPublish)
        {
            _goesDownOnPublish = false;
            _down = true;
        }

        if (_down)
        {
            Interlocked.Increment(ref _unconfirmed);
            WentDown.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        if (!_queues.TryGetValue(queue, out var target))
        {
            throw new MessageNotConfirmedException($"The queue '{queue}' does not exist.");
        }

        target.Enqueue(JsonSerializer.SerializeToUtf8Bytes(message));
    }
}
