using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;

namespace Endatix.Infrastructure.Features.WebHooks;

/// <summary>
/// Turns a webhook event into one delivery job per configured endpoint, so each endpoint gets its own retries and
/// a failing one cannot hold up, or re-send to, the others.
/// </summary>
internal sealed class WebHookEndpointExpander(WebHookEventConfigReader configReader)
    : IOutboxSubscriberExpander<WebHookDeliveryPayload>
{
    public async Task<IReadOnlyList<OutboxSubscriber<WebHookDeliveryPayload>>> ExpandAsync(
        IOutboxMessage message,
        long tenantId,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveAsync(message, tenantId, cancellationToken);
        if (resolved?.Event is not { IsEnabled: true, WebHookEndpoints: { } endpoints })
        {
            return [];
        }
        return
        [
            .. endpoints
                .Where(endpoint => !string.IsNullOrEmpty(endpoint.Url))
                .Select(endpoint => WebHookEndpointKey.Of(endpoint.Url))
                .Distinct(StringComparer.Ordinal)
                .Select(resolved.Bind)
                .Select(destination => Subscriber(message.Id, destination)),
        ];
    }

    private static OutboxSubscriber<WebHookDeliveryPayload> Subscriber(long id, WebHookDestination destination) =>
        new(destination.Key, new(id, destination.Key) { OwnerFormId = destination.OwnerFormId, Generation = destination.Generation });

    // No endpoints for an event that is not a webhook event, is not configured, or is switched off.
    private async Task<ResolvedWebHookEvent?> ResolveAsync(
        IOutboxMessage message,
        long tenantId,
        CancellationToken cancellationToken)
    {
        if (!WebHookEvents.TryGetOperation(message.EventType, out var operation))
        {
            return null;
        }

        using var document = JsonDocument.Parse(message.Payload);
        var formId = message.GetRequiredIdProp(document.RootElement, "formId");
        return await configReader.ResolveAsync(
            new WebHookEventLookup(tenantId, operation.EventName, formId), cancellationToken);
    }
}
