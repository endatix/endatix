using System.Collections.Concurrent;
using Endatix.Messaging;

namespace Endatix.Infrastructure.Tests.Features.Outbox;

/// <summary>A broker whose queues confirm at once, unless a test makes one refuse or never confirm.</summary>
internal sealed class FakeMessagePublisher : IMessagePublisher
{
    private readonly ConcurrentDictionary<string, bool> _refusing = new();
    private readonly ConcurrentDictionary<string, bool> _silent = new();

    public bool CanPublish { get; set; } = true;

    public ConcurrentQueue<(string Queue, CloudEvent Message)> Published { get; } = new();

    /// <summary>Completes when a publish to a queue that never confirms has started.</summary>
    public TaskCompletionSource SilentPublishStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Refuse(string queue) => _refusing[queue] = true;

    public void NeverConfirm(string queue) => _silent[queue] = true;

    public async Task PublishAsync(string queue, CloudEvent message, CancellationToken cancellationToken)
    {
        if (_refusing.ContainsKey(queue))
        {
            throw new MessageNotConfirmedException($"The queue '{queue}' refused event {message.Id}.");
        }

        if (_silent.ContainsKey(queue))
        {
            SilentPublishStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        Published.Enqueue((queue, message));
    }
}
