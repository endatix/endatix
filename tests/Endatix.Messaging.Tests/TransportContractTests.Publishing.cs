using System.Text.Json;

namespace Endatix.Messaging.Tests;

public abstract partial class TransportContractTests
{
    [Fact]
    public async Task CanPublish_HealthyBroker_IsTrue()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("one");
        await transport.EnsureAsync(queue, Cancellation);

        // Act
        await PublishAsync(transport, queue, Message());

        // Assert
        transport.CanPublish.Should().BeTrue();
    }

    [Fact]
    public async Task Publish_QueueMissing_ThrowsMessageNotConfirmedException()
    {
        // Arrange
        await using var transport = Open();
        await transport.EnsureAsync(Queue("one"), Cancellation);
        var missing = Queue("missing");

        // Act
        var publish = () => PublishAsync(transport, missing, Message());

        // Assert
        await publish.Should().ThrowAsync<MessageNotConfirmedException>().WithMessage($"*'{missing.Name}'*");
    }

    [Fact]
    public async Task Publish_EventWithoutAnId_ThrowsArgumentExceptionAndSendsNothing()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("unreadable");
        await transport.EnsureAsync(queue, Cancellation);

        // Act
        var publish = () => PublishAsync(transport, queue, Message() with { Id = "" });

        // Assert
        await publish.Should().ThrowAsync<ArgumentException>();
        var marker = Message() with { Id = "marker" };
        await PublishAsync(transport, queue, marker);
        AssertFirstDelivery(await ReceiveAsync(transport, queue), marker);
    }

    [Fact]
    public async Task Publish_DataIsAnEmptyJsonElement_ThrowsArgumentException()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("one");
        await transport.EnsureAsync(queue, Cancellation);

        // Act
        var publish = () => PublishAsync(transport, queue, Message() with { Data = new JsonElement() });

        // Assert
        await publish.Should().ThrowExactlyAsync<ArgumentException>().WithParameterName("message");
    }

    [Fact]
    public async Task Publish_IdLongerThan255Bytes_ThrowsArgumentException()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("one");
        await transport.EnsureAsync(queue, Cancellation);

        // Act
        var publish = () => PublishAsync(transport, queue, Message() with { Id = new string('é', 128) });

        // Assert
        await publish.Should().ThrowExactlyAsync<ArgumentException>().WithParameterName("message");
    }

    [Fact]
    public async Task Publish_Id255Bytes_DeliversIt()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("one");
        await transport.EnsureAsync(queue, Cancellation);
        var message = Message() with { Id = new string('é', 127) + "a" };

        // Act
        await PublishAsync(transport, queue, message);

        // Assert
        (await ReceiveAsync(transport, queue)).Message.Id.Should().Be(message.Id);
    }

    [Fact]
    public async Task Publish_QueueName255Bytes_PassesTheLengthCheck()
    {
        // Arrange
        await using var transport = Open();

        // Act
        var publish = () => transport.PublishAsync(new string('q', 255), Message(), Cancellation);

        // Assert
        await publish.Should().ThrowExactlyAsync<MessageNotConfirmedException>();
    }

    [Fact]
    public async Task Publish_QueueNameLongerThan255Bytes_ThrowsArgumentException()
    {
        // Arrange
        await using var transport = Open();

        // Act
        var publish = () => transport.PublishAsync(new string('q', 256), Message(), Cancellation);

        // Assert
        await publish.Should().ThrowExactlyAsync<ArgumentException>().WithParameterName("queue");
    }
}
