using System.Diagnostics;

namespace Endatix.Messaging.Tests;

public sealed class InMemoryTransportTests : TransportContractTests
{
    protected override ITestTransport Open() => new InMemoryTransport();
    protected override bool IsDurable => false;
    protected override ProcessStartInfo HoldingConsumer(string queue) =>
        throw new NotSupportedException("A child process cannot read queues held in this process's memory.");
}
