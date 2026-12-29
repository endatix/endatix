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
        await transport.CreateQueueAsync(queue, Cancellation);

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
        await transport.CreateQueueAsync(Queue("one"), Cancellation);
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
        await transport.CreateQueueAsync(queue, Cancellation);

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
        await transport.CreateQueueAsync(queue, Cancellation);

        // Act
        var publish = () => PublishAsync(transport, queue, Message() with { Data = new JsonElement() });

        // Assert
        await publish.Should().ThrowExactlyAsync<ArgumentException>().WithParameterName("message");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Publish_BlankQueueName_ThrowsArgumentException(string queue)
    {
        // Arrange
        await using var transport = Open();

        // Act
        var publish = () => transport.PublishAsync(queue, Message(), Cancellation);

        // Assert
        await publish.Should().ThrowAsync<ArgumentException>().WithParameterName(nameof(queue));
    }
}
