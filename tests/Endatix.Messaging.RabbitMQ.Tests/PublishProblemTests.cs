using System.Threading.Channels;

namespace Endatix.Messaging.RabbitMQ.Tests;

public sealed class PublishProblemTests
{
    [Fact]
    public void Problem_ChannelClosedException_IsAClosedConnection()
    {
        // Arrange
        var closed = new ChannelClosedException(new IOException("Broken pipe"));

        // Act
        var problem = RabbitMqMessagePublisher.Problem(closed, TimeSpan.FromSeconds(10), CancellationToken.None);

        // Assert
        problem.Should().StartWith("the channel or the connection closed");
    }
}
