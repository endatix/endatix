namespace Endatix.Core.Infrastructure.Domain;

/// <summary>
/// An <see cref="IIntegrationEvent"/> that names the tenant it belongs to. The outbox stamps its row with this tenant
/// when the raising aggregate is not tenant-owned; a tenant-owned aggregate's tenant always wins.
/// An event that names more than one tenant, such as <c>TenantContextChangedEvent</c>, does not implement it, and its row
/// keeps the default tenant.
/// </summary>
public interface ITenantScopedEvent : IIntegrationEvent
{
    /// <summary>The tenant the event belongs to.</summary>
    long TenantId { get; }
}
