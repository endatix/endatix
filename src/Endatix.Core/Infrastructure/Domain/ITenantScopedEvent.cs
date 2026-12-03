namespace Endatix.Core.Infrastructure.Domain;

/// <summary>
/// An <see cref="IIntegrationEvent"/> that names the tenant it belongs to. The outbox stamps its row with this tenant
/// rather than the raising aggregate's, for an event raised on an aggregate that no tenant owns.
/// </summary>
public interface ITenantScopedEvent : IIntegrationEvent
{
    /// <summary>The tenant the event belongs to.</summary>
    long TenantId { get; }
}
