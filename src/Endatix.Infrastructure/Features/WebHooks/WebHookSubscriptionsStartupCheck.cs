using Endatix.Infrastructure.Features.Outbox;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.WebHooks;

/// <summary>
/// Logs a warning at startup for each webhook event type no outbox subscription listens to: such an event would be
/// marked sent without a webhook.
/// </summary>
internal sealed partial class WebHookSubscriptionsStartupCheck(
    OutboxSubscriptions subscriptions,
    ILogger<WebHookSubscriptionsStartupCheck> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var eventType in WebHookEvents.EventTypes.Where(eventType => subscriptions.For(eventType).Count == 0))
        {
            LogUnhandled(eventType);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Webhook event type '{EventType}' has no outbox subscription; its events are marked sent without a webhook.")]
    private partial void LogUnhandled(string eventType);
}
