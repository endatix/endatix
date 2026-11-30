using System.Globalization;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Messaging;
using Endatix.Outbox.Engine;

namespace Endatix.Hosting.Outbox;

internal sealed class BrokerRelayReadiness
{
    public bool Verified { get; set; }
}

internal sealed class BrokerIntegrationEventPublisher(IMessagePublisher publisher, IMessageTopology topology, BrokerRelayReadiness readiness)
    : IIntegrationEventPublisher
{
    internal const string TENANT_HEADER = "tenant";
    internal const string TRACE_HEADER = "traceparent";

    public async Task PublishAsync(IOutboxMessage message, CancellationToken cancellationToken)
    {
        if (!readiness.Verified)
        {
            throw new InvalidOperationException("Outbox publication requires verified relay topology.");
        }
        message = LegacyOutboxEvents.Translate(message);
        try
        {
            await publisher.PublishAsync(EnvelopeFor(message), cancellationToken);
        }
        catch (UnroutableMessageException) when (!topology.All.Any(binding => binding.Topics.Contains(message.EventType, StringComparer.Ordinal)))
        {
            // Older relays can publish to a newer binding. Only an actual return proves nobody received it.
        }
    }

    private static Envelope EnvelopeFor(IOutboxMessage message)
    {
        var id = message.Id.ToString(CultureInfo.InvariantCulture);
        Dictionary<string, string> headers = new() { [TENANT_HEADER] = message.TenantId.ToString(CultureInfo.InvariantCulture) };
        var parent = JobQueueIntegrationEventPublisher.ParentOf(message);
        if (parent != default)
        {
            headers[TRACE_HEADER] = $"00-{parent.TraceId}-{parent.SpanId}-01";
        }
        return new Envelope(id, message.EventType, id, headers);
    }
}
