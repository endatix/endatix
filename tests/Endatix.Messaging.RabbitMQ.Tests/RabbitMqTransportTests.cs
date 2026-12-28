using System.Diagnostics;
using Endatix.Messaging.Tests;

namespace Endatix.Messaging.RabbitMQ.Tests;

[Collection(nameof(RabbitMqCollection))]
public sealed class RabbitMqTransportTests(RabbitMqFixture fixture) : TransportContractTests
{
    protected override ITestTransport Open() => fixture.Open();
    protected override bool IsDurable => true;

    protected override ProcessStartInfo HoldingConsumer(string queue)
    {
        var program = Path.Combine(AppContext.BaseDirectory, "Endatix.Messaging.RabbitMQ.HoldingConsumer");
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? $"{program}.exe" : program, queue);
        foreach (var (key, value) in fixture.Settings)
        {
            start.Environment[key.Replace(":", "__", StringComparison.Ordinal)] = value;
        }
        return start;
    }
}
