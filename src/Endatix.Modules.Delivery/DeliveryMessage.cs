using System.Text;
using Endatix.Modules.Delivery.Contracts;

namespace Endatix.Modules.Delivery;

internal sealed class DeliveryMessage
{
    private const int MAXIMUM_CONTENT_BYTES = 256 * 1024;
    public long Id { get; set; }
    public long TenantId { get; private init; }
    public required string EventKey { get; init; }
    public string? EventType { get; private init; }
    public required string ContentType { get; init; }
    public required string Content { get; init; }
    public int ContentBytes { get; private init; }
    public DateTimeOffset OccurredAt { get; private init; }
    public DateTimeOffset CreatedAt { get; private init; }
    public bool CanSend => ContentBytes <= MAXIMUM_CONTENT_BYTES;

    internal static DeliveryMessage Capture(long tenant, MessageInput input, DateTimeOffset now)
    {
        var bytes = Encoding.UTF8.GetByteCount(input.Content);
        return new()
        {
            TenantId = tenant,
            EventKey = input.EventKey,
            EventType = input.EventType,
            ContentType = input.ContentType,
            Content = bytes <= MAXIMUM_CONTENT_BYTES ? input.Content : string.Empty,
            ContentBytes = bytes,
            OccurredAt = input.OccurredAt.ToUniversalTime(),
            CreatedAt = now
        };
    }
}
