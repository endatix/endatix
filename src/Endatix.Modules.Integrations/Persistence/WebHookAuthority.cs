namespace Endatix.Modules.Integrations.Persistence;

internal sealed class WebHookAuthority
{
    public short Id { get; private set; } = 1;
}

internal sealed record ConvertedWebHookBinding(
    long TenantId,
    long OutboxMessageId,
    long EndpointId,
    long? OwnerFormId,
    byte[] DestinationKey,
    Guid Generation);
