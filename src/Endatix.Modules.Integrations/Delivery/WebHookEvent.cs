using System.Globalization;
using System.Text.Json;
using Endatix.Core.Features.WebHooks;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Outbox.Engine;

namespace Endatix.Modules.Integrations.Delivery;

internal sealed record WebHookEvent(long TenantId, long FormId, long OutboxId, MessageInput Message)
{
    internal static WebHookEvent Read(IOutboxMessage row)
    {
        if (!WebHookEvents.TryGetOperation(row.EventType, out var operation))
        {
            throw new OutboxPermanentFailureException("The event is not a webhook event.");
        }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(row.TenantId);
        using var payload = JsonDocument.Parse(row.Payload);
        var form = row.GetRequiredIdProp(payload.RootElement, "formId");
        var envelope = new WebHookMessage<JsonElement>(row.Id, operation, payload.RootElement);
        var content = JsonSerializer.Serialize(envelope, WebHookServer.WireOptions);
        return new(row.TenantId, form, row.Id, new(row.Id.ToString(CultureInfo.InvariantCulture),
            operation.EventName, "application/json", content, row.OccurredAt));
    }

    internal DeliveryDestination Destination(long endpointId) =>
        new(new(TenantId, "webhook_endpoint", endpointId), "webhook", 0, Message.EventKey);
}
