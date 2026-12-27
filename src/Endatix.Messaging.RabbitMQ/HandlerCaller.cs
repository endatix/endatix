using Microsoft.Extensions.Logging;

namespace Endatix.Messaging.RabbitMQ;

/// <summary>What to do with a message, and the handler's task, which is still running when it missed its deadline.</summary>
internal sealed record Answer(OutcomeKind Outcome, Task Handler);

/// <summary>Calls the handler for one message and turns whatever happens into an answer, at the latest at the deadline.</summary>
internal sealed class HandlerCaller(Subscription subscription, Func<Delivery, CancellationToken, Task<Outcome>> handler, ILogger logger)
{
    internal async Task<Answer> CallAsync(QueuedMessage message, CancellationToken stopping)
    {
        CloudEvent cloudEvent;
        try
        {
            cloudEvent = CloudEvent.Read(message.Body);
        }
        catch (InvalidMessageException invalid)
        {
            logger.LogMessageUnreadable(subscription.Queue, invalid.Message);
            return new(OutcomeKind.GiveUp, Task.CompletedTask);
        }
        return await CallAsync(new Delivery(cloudEvent, message.DeliveryCount), stopping);
    }

    private async Task<Answer> CallAsync(Delivery delivery, CancellationToken stopping)
    {
        // Not disposed, because the handler can outlive this call. It has no timer, so there is nothing to free.
        var cancellation = new CancellationTokenSource();
        // Not a linked source: a callback the handler registered would then run here, and could hold up the deadline.
        await using var onStop = stopping.Register(() => cancellation.CancelAsync().Observe());
        var running = Task.Run(() => handler(delivery, cancellation.Token), CancellationToken.None);
        running.Observe();
        var outcome = await OutcomeAsync(delivery, running, stopping);
        if (!running.IsCompleted)
        {
            cancellation.CancelAsync().Observe();
        }
        return new(outcome, running);
    }

    private async Task<OutcomeKind> OutcomeAsync(Delivery delivery, Task<Outcome> running, CancellationToken stopping)
    {
        try
        {
            var outcome = await running.WaitAsync(subscription.HandlerDeadline, CancellationToken.None);
            return outcome.Kind == OutcomeKind.GiveUp ? GiveUp(delivery, outcome.Reason) : outcome.Kind;
        }
        catch (InvalidMessageException invalid)
        {
            return GiveUp(delivery, invalid.Message);
        }
        catch (Exception exception)
        {
            LogFailure(delivery, running.IsCompleted ? exception : null, stopping);
            return OutcomeKind.TryAgain;
        }
    }

    private void LogFailure(Delivery delivery, Exception? thrown, CancellationToken stopping)
    {
        if (thrown is null)
        {
            logger.LogDeadlineMissed(delivery.Message.Id, subscription.Queue, subscription.HandlerDeadline, delivery.DeliveryCount);
        }
        else if (!stopping.IsCancellationRequested)
        {
            logger.LogHandlerFailed(thrown, delivery.Message.Id, subscription.Queue, delivery.DeliveryCount);
        }
    }

    private OutcomeKind GiveUp(Delivery delivery, string? reason)
    {
        logger.LogMessageGivenUp(delivery.Message.Id, subscription.Queue, reason);
        return OutcomeKind.GiveUp;
    }
}
