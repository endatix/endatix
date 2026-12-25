using RabbitMQ.Client;

namespace Endatix.Messaging.RabbitMQ.Tests;

public sealed class QueueReaderTests
{
    [Fact]
    public async Task OpenAsync_AnyHandlerDeadline_AsksTheBrokerToWaitThatLongPlusTheMargin()
    {
        // Arrange
        var channel = Substitute.For<IChannel>();
        IDictionary<string, object?>? arguments = null;
        channel.BasicConsumeAsync("queue", false, "", false, false, Arg.Do<IDictionary<string, object?>?>(given => arguments = given),
            Arg.Any<IAsyncBasicConsumer>(), Arg.Any<CancellationToken>()).Returns("tag");

        // Act
        await using var reader = await QueueReader.OpenAsync(channel, new("queue", 1, TimeSpan.FromMinutes(45)), CancellationToken.None);

        // Assert
        arguments.Should().ContainKey("x-consumer-timeout").WhoseValue.Should().Be((long)TimeSpan.FromMinutes(46).TotalMilliseconds);
    }
}
