using System.Diagnostics;

namespace Endatix.Messaging.Tests;

public sealed class InMemoryTransportTests : TransportContractTests
{
    protected override IMessageTransport Open() => new InMemoryTransport();
    protected override IDeadLetterAdmin DeadLetters(IMessageTransport transport) => (IDeadLetterAdmin)transport;
    protected override bool IsDurable => false;
    protected override ProcessStartInfo HoldingConsumer(string queue) => throw new NotSupportedException("Process-local queues cannot be consumed by a child process.");
}
