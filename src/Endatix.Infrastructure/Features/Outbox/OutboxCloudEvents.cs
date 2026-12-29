using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Endatix.Messaging;
using Endatix.Outbox.Engine;

namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>An outbox row as the CloudEvent a broker carries: the envelope from the row's columns, the data its small body.</summary>
internal static class OutboxCloudEvents
{
    public const string Source = "/endatix/core";

    public const string SchemaBaseAddress = "https://docs.endatix.com/schemas/";

    private const string JSON = "application/json";

    /// <summary>The event for <paramref name="message"/>, traced under <paramref name="publish"/> when one is recorded.</summary>
    /// <exception cref="OutboxPermanentFailureException">
    /// The row has no small body, or one that is not JSON. Publishing the full payload instead could put personal data on
    /// the broker, and no retry can give the row a body.
    /// </exception>
    public static CloudEvent From(IOutboxMessage message, Activity? publish) => new()
    {
        Id = message.Id.ToString(CultureInfo.InvariantCulture),
        Source = Source,
        Type = message.EventType,
        Time = message.OccurredAt,
        DataContentType = JSON,
        DataSchema = $"{SchemaBaseAddress}{message.EventType}.v{message.SchemaVersion.ToString(CultureInfo.InvariantCulture)}.yaml",
        TenantId = message.TenantId.ToString(CultureInfo.InvariantCulture),
        TraceParent = TraceParentOf(message, publish),
        Data = DataOf(message),
    };

    private static JsonElement DataOf(IOutboxMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.MessageBody))
        {
            throw new OutboxPermanentFailureException(
                $"Outbox message {message.Id} ({message.EventType}) has no message body, so it cannot be published to the " +
                "broker. Its event type needs an agreed message format before broker delivery is switched on.");
        }

        try
        {
            using var body = JsonDocument.Parse(message.MessageBody);
            return body.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new OutboxPermanentFailureException(
                $"Outbox message {message.Id} ({message.EventType}) has a message body that is not JSON, so it cannot be " +
                "published to the broker.",
                exception);
        }
    }

    // The span that publishes is the parent a consumer continues from; without a recorded span, the row's own trace is.
    private static string? TraceParentOf(IOutboxMessage message, Activity? publish)
    {
        var parent = OutboxTelemetry.ParentOf(message);
        if (parent == default)
        {
            return null;
        }

        var span = publish?.TraceId == parent.TraceId ? publish.SpanId : parent.SpanId;
        return $"00-{parent.TraceId.ToHexString()}-{span.ToHexString()}-01";
    }
}
