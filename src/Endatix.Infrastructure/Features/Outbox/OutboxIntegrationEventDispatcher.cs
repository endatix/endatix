using System.Diagnostics;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Framework.Serialization;
using Endatix.Infrastructure.Identity.Authentication;

namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>
/// Turns the <see cref="IIntegrationEvent"/> domain events raised on tracked aggregates into
/// <see cref="OutboxMessage"/> rows, so they are persisted atomically with the aggregate write
/// (invoked from <c>AppDbContext.ProcessEntities</c> inside <c>SaveChanges</c>).
/// </summary>
/// <remarks>
/// Capture is intentionally generic — it never switches on concrete event types, so adding a new
/// integration event costs zero dispatcher/relay changes. Plain <see cref="DomainEventBase"/> events
/// that are not <see cref="IIntegrationEvent"/> are ignored here (they stay in-process via MediatR).
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("csharpsquid", "S2325:Methods and properties that don't access instance data should be static", Justification = "Public injectable service consumed by downstream DbContexts (endatix-saas); static would break them.")]
public sealed class OutboxIntegrationEventDispatcher
{
    // Web defaults (camelCase) — payloads are opaque JSON to the relay; consumers own their shape.
    // LongToStringConverter keeps long IDs as strings on the wire, byte-compatible with the existing
    // webhook payloads (WebHookServer applies the same converter today).
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new LongToStringConverter() }
    };

    /// <summary>
    /// Builds an <see cref="OutboxMessage"/> for every <see cref="IIntegrationEvent"/> on the given
    /// entities and removes those events. The caller is responsible for persisting the returned rows
    /// (stamping <c>Id</c>/<c>CreatedAt</c> as it adds them).
    /// </summary>
    /// <param name="entities">Tracked entities that may carry domain events.</param>
    public IReadOnlyList<OutboxMessage> Capture(IEnumerable<HasDomainEventsBase> entities)
    {
        var messages = new List<OutboxMessage>();

        foreach (var entity in entities)
        {
            var integrationEvents = entity.DomainEvents
                .Where(domainEvent => domainEvent is IIntegrationEvent)
                .ToList();

            if (integrationEvents.Count == 0)
            {
                continue;
            }

            // A tenant-owned aggregate carries the authoritative tenant. A non-tenant-owned (global)
            // aggregate's event is app-level unless the event names its own tenant.
            var aggregateTenantId = (entity as ITenantOwned)?.TenantId;

            foreach (var domainEvent in integrationEvents)
            {
                var integrationEvent = (IIntegrationEvent)domainEvent;
                var tenantId = aggregateTenantId
                    ?? (domainEvent as ITenantScopedEvent)?.TenantId
                    ?? AuthConstants.DEFAULT_TENANT_ID;

                // Materialize both bodies now, while the aggregate is still live (late-bound fields resolved).
                // A null payload is stored as the JSON literal rather than aborting the whole SaveChanges.
                messages.Add(new OutboxMessage(
                    eventType: integrationEvent.EventType,
                    payload: Serialize(integrationEvent.GetPayload()) ?? "null",
                    tenantId: tenantId,
                    occurredAt: domainEvent.DateOccurred,
                    schemaVersion: integrationEvent.SchemaVersion,
                    traceId: Activity.Current?.TraceId.ToString())
                {
                    MessageBody = Serialize(integrationEvent.GetMessageBody())
                });
            }

            // Remove only what we captured — any non-integration domain events stay in-process.
            entity.RemoveDomainEvents(integrationEvents);
        }

        return messages;
    }

    /// <summary>Serializes with the runtime type, so derived properties are included.</summary>
    private static string? Serialize(object? body) =>
        body is null ? null : JsonSerializer.Serialize(body, body.GetType(), SerializerOptions);
}
