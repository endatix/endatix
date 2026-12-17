using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;

namespace Endatix.Infrastructure.Tests.Features.Outbox;

internal sealed record OutboxMessageStub(long Id, string EventType, string Payload, long TenantId) : IOutboxMessage
{
    public DateTimeOffset OccurredAt => DateTimeOffset.UnixEpoch;
    public int SchemaVersion => 1;
    public int Attempts => 0;
    public string? TraceId => null;
}

