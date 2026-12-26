using System.Text.Json;

namespace Endatix.Messaging.RabbitMQ.Tests;

public sealed class QueueSettingsTests
{
    [Fact]
    public void Values_NoArgumentsOrPolicyInTheAnswer_ReturnsNone()
    {
        // Arrange
        var settings = JsonSerializer.Deserialize<QueueSettings>("""{"type":"quorum"}""")!;

        // Act
        var values = settings.Values("overflow");

        // Assert
        values.Should().BeEmpty();
    }
}
