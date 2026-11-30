using System.Diagnostics;
using Endatix.Messaging.RabbitMQ;

namespace Endatix.Messaging.Tests;

[CollectionDefinition(nameof(RabbitMqFixture))]
public sealed class RabbitMqCollection : ICollectionFixture<RabbitMqFixture>;

[Collection(nameof(RabbitMqFixture))]
public sealed class RabbitMqTransportTests(RabbitMqFixture fixture) : TransportContractTests
{
    protected override bool IsDurable => true;
    protected override IMessageTransport Open() => new RabbitMqTransport(fixture.Endpoint, management: fixture.Management);
    protected override IDeadLetterAdmin DeadLetters(IMessageTransport transport) => (IDeadLetterAdmin)transport;

    protected override ProcessStartInfo HoldingConsumer(string queue)
    {
        var start = new ProcessStartInfo("dotnet");
        // The helper shares the test output directory, including libraries supplied by the test host's shared framework.
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(Path.ChangeExtension(typeof(RabbitMqTransportTests).Assembly.Location, ".runtimeconfig.json"));
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "HoldingConsumer.dll"));
        start.ArgumentList.Add(queue);
        start.Environment["BROKER_URI"] = fixture.Broker.GetConnectionString();
        return start;
    }
}
