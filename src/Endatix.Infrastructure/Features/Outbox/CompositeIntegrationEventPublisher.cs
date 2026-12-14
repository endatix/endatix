using Endatix.Core.Entities;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>
/// Fans a claimed outbox row out to every registered <see cref="IOutboxIntegrationEventHandler"/>
/// whose <see cref="IOutboxIntegrationEventHandler.EventTypes"/> includes the message event type.
/// </summary>
/// <remarks>
/// A handler's failure is wrapped with the handler's name, so the relay retries the message. An
/// <see cref="OutboxPermanentFailureException"/> passes through unwrapped, because the relay fails the message at
/// once only when it sees that exception itself. An <see cref="IBestEffortOutboxHandler"/> runs first and only on
/// the message's first attempt, and its failure is logged: no other handler decides whether it runs, and no retry
/// runs it again.
/// </remarks>
internal sealed partial class CompositeIntegrationEventPublisher(
    IEnumerable<IOutboxIntegrationEventHandler> handlers,
    ILogger<CompositeIntegrationEventPublisher> logger,
    IEnumerable<AppLevelOutboxWork>? appLevelWorks = null) : IIntegrationEventPublisher
{
    private readonly IOutboxIntegrationEventHandler[] _handlers = handlers.ToArray();
    private readonly Dictionary<Type, AppLevelOutboxWork> _appLevelWorks =
        (appLevelWorks ?? []).ToDictionary(work => work.WorkType);

    /// <inheritdoc />
    public async Task PublishAsync(IOutboxMessage message, CancellationToken cancellationToken)
    {
        message = LegacyOutboxEvents.Translate(message);
        var matched = MatchedHandlers(message);
        if (matched.Length == 0)
        {
            LogNoHandler(message);
            return;
        }

        if (message.Attempts == 0)
        {
            foreach (var handler in matched.Where(IsBestEffort))
            {
                await TryBestEffortAsync(handler, message, cancellationToken);
            }
        }

        foreach (var handler in matched.Where(handler => !IsBestEffort(handler)))
        {
            await RunAsync(handler, message, cancellationToken);
        }
    }

    private static bool IsRelayCancellation(Exception exception, CancellationToken cancellationToken) =>
        exception is OperationCanceledException && cancellationToken.IsCancellationRequested;

    private static bool IsBestEffort(IOutboxIntegrationEventHandler handler) => handler is IBestEffortOutboxHandler;

    private async Task TryBestEffortAsync(
        IOutboxIntegrationEventHandler handler, IOutboxMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await handler.HandleAsync(message, cancellationToken);
        }
        catch (Exception exception) when (!IsRelayCancellation(exception, cancellationToken))
        {
            LogBestEffortFailed(handler.GetType().Name, message.Id, message.EventType, exception);
        }
    }

    private static async Task RunAsync(
        IOutboxIntegrationEventHandler handler, IOutboxMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await handler.HandleAsync(message, cancellationToken);
        }
        catch (Exception ex) when (ex is not OutboxPermanentFailureException && !IsRelayCancellation(ex, cancellationToken))
        {
            throw new InvalidOperationException(
                $"Outbox handler {handler.GetType().Name} failed for message {message.Id} ({message.EventType}).",
                ex);
        }
    }

    private IOutboxIntegrationEventHandler[] MatchedHandlers(IOutboxMessage message)
    {
        var matched = _handlers
            .Where(handler => handler.EventTypes.Contains(message.EventType, StringComparer.Ordinal))
            .Where(handler => !AppLevelWorkSkips(handler, message))
            .ToArray();
        ThrowIfAppLevelWorkGetsATenantRow(matched, message);
        return matched;
    }

    // App-level work whose onlyWhen filters out a tenant row is passed over, so it never blocks the other handlers.
    private bool AppLevelWorkSkips(IOutboxIntegrationEventHandler handler, IOutboxMessage message) =>
        message.TenantId != OutboxAppLevel.NoTenant
        && _appLevelWorks.TryGetValue(handler.GetType(), out var work)
        && OutboxWorkFilter.Skips(work.OnlyWhen, message);

    // Checked before any handler runs, so the message fails whole, as it does when the relay enqueues jobs.
    private void ThrowIfAppLevelWorkGetsATenantRow(IOutboxIntegrationEventHandler[] matched, IOutboxMessage message)
    {
        if (message.TenantId == OutboxAppLevel.NoTenant)
        {
            return;
        }

        var appLevel = matched.FirstOrDefault(handler => _appLevelWorks.ContainsKey(handler.GetType()));
        if (appLevel is not null)
        {
            throw new InvalidOperationException(
                $"Outbox message {message.Id} ({message.EventType}) names a tenant, but {appLevel.GetType().Name} " +
                $"is app-level work and runs on app-level messages only.");
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox handler {Handler} failed for message {MessageId} ({EventType}); it is not retried.")]
    private partial void LogBestEffortFailed(string handler, long messageId, string eventType, Exception exception);

    // Most lifecycle events have no built-in subscriber, so their rows are routine; an unknown type is worth a look.
    private void LogNoHandler(IOutboxMessage message)
    {
        if (SubmissionLifecycleEvent.EventTypes.All.Contains(message.EventType, StringComparer.Ordinal))
        {
            LogNoLifecycleHandler(message.Id, message.EventType);
            return;
        }

        LogNoHandler(message.Id, message.EventType);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Outbox message {MessageId} has no handler for event type '{EventType}'.")]
    private partial void LogNoHandler(long messageId, string eventType);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Outbox message {MessageId} has no handler for lifecycle event type '{EventType}'.")]
    private partial void LogNoLifecycleHandler(long messageId, string eventType);
}
