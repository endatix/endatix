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

    public Task PublishAsync(IOutboxMessage message, CancellationToken cancellationToken)
    {
        if (!readiness.Verified)
        {
            throw new InvalidOperationException("Outbox publication requires verified relay topology.");
        }
        message = LegacyOutboxEvents.Translate(message);
        if (!topology.All.Any(binding => binding.Topics.Contains(message.EventType, StringComparer.Ordinal)))
        {
            return Task.CompletedTask;
        }

        return publisher.PublishAsync(EnvelopeFor(message), cancellationToken);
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
