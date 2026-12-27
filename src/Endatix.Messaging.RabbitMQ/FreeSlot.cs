namespace Endatix.Messaging.RabbitMQ;

/// <summary>Handles one message at a time, and subscribes again whenever its reader ends.</summary>
internal sealed class FreeSlot(QueueSubscriber subscriber, HandlerCaller handler, CancellationToken stopping)
{
    /// <summary>Runs until the consumer stops and the message in hand is settled.</summary>
    internal async Task RunAsync(QueueReader first)
    {
        for (var reader = first; reader is not null; reader = await subscriber.ReopenAsync(stopping))
        {
            await using (reader)
            {
                await ReadAsync(reader);
            }
        }
    }

    private async Task ReadAsync(QueueReader reader)
    {
        await using var onStop = stopping.Register(() => _ = reader.StopAsync());
        await foreach (var message in reader.Messages)
        {
            if (stopping.IsCancellationRequested)
            {
                await reader.ReturnAsync(message);
            }
            else
            {
                await HandleAsync(reader, message);
            }
        }
    }

    private async Task HandleAsync(QueueReader reader, QueuedMessage message)
    {
        var answer = await handler.CallAsync(message, stopping);
        if (!answer.Handler.IsCompleted)
        {
            // The slot stays taken until the handler ends, so the message must not come straight back to it.
            await reader.StopAsync();
        }
        await SettleAsync(reader, message, answer.Outcome);
        await answer.Handler.WaitAsync(stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private Task SettleAsync(QueueReader reader, QueuedMessage message, OutcomeKind outcome) => outcome switch
    {
        OutcomeKind.Done => reader.AcknowledgeAsync(message),
        OutcomeKind.GiveUp => reader.GiveUpAsync(message),
        _ when stopping.IsCancellationRequested => reader.ReturnAsync(message),
        _ => reader.FailAsync(message)
    };
}
