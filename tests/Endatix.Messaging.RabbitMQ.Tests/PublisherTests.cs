using System.Text.Json;
using RabbitMQ.Client;

namespace Endatix.Messaging.RabbitMQ.Tests;

[Collection(nameof(RabbitMqCollection))]
public sealed class PublisherTests(RabbitMqFixture fixture)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PublishAsync_Event_ArrivesAsAPersistentCloudEventNamedByItsId()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        var message = TestMessages.Message("event-1") with { TenantId = "7", Data = JsonElement.Parse("""{"formId":"1"}""") };

        // Act
        await transport.PublishAsync(queue, message, Cancellation);

        // Assert
        var arrived = await transport.TakeAsync(queue);
        arrived.BasicProperties.ContentType.Should().Be("application/cloudevents+json");
        arrived.BasicProperties.Persistent.Should().BeTrue();
        arrived.BasicProperties.MessageId.Should().Be("event-1");
        (arrived.BasicProperties.Headers ?? new Dictionary<string, object?>()).Should().NotContainKey("x-delivery-count");
        JsonSerializer.Serialize(CloudEvent.Read(arrived.Body)).Should().Be(JsonSerializer.Serialize(message));
    }

    [Fact]
    public async Task PublishAsync_QueueIsFull_ThrowsThatTheQueueRefusedIt()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        // A quorum queue that rejects publishes takes one while it holds no more than max-length, and refuses the next.
        await fixture.SetPolicyAsync(queue, """{"max-length":0}""");
        await transport.PublishIdsAsync(queue, "1");

        // Act
        var publish = () => transport.PublishAsync(queue, TestMessages.Message("2"), Cancellation);

        // Assert
        await publish.Should().ThrowAsync<MessageNotConfirmedException>()
            .WithMessage($"RabbitMQ did not confirm the 'tested' event 2 in the queue '{queue}': the queue refused it.");
        (await transport.WaitingAsync(queue)).Should().Be(1);
    }

    [Fact]
    public async Task PublishAsync_QueueDeletedAfterAPublish_ThrowsAndTheNextPublishSucceeds()
    {
        // Arrange
        await using var transport = fixture.Open();
        var deleted = await transport.DeclareAsync();
        var other = await transport.DeclareAsync();
        await transport.PublishIdsAsync(deleted, "1");
        await (await transport.OwnerAsync()).QueueDeleteAsync(deleted, cancellationToken: Cancellation);

        // Act
        var publish = () => transport.PublishAsync(deleted, TestMessages.Message("2"), Cancellation);

        // Assert
        await publish.Should().ThrowAsync<MessageNotConfirmedException>().WithMessage("*: the queue does not exist.");
        await transport.PublishIdsAsync(other, "3");
        (await transport.TakeAsync(other)).BasicProperties.MessageId.Should().Be("3");
    }

    [Fact]
    public async Task PublishAsync_ManyCallersAtOnce_ConfirmsEachCopy()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        var ids = Enumerable.Range(1, 50).Select(id => $"{id}").ToArray();

        // Act
        await Task.WhenAll(ids.Select(id => transport.PublishAsync(queue, TestMessages.Message(id), Cancellation)));

        // Assert
        (await transport.WaitingAsync(queue)).Should().Be(50);
    }

    [Fact]
    public async Task PublishAsync_MoreCallersThanTheBrokerAllowsChannels_ConfirmsEachCopy()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        // RabbitMQ 4.4 allows 256 channels on a connection by default.
        var ids = Enumerable.Range(1, 300).Select(id => $"{id}").ToArray();

        // Act
        await Task.WhenAll(ids.Select(id => transport.PublishAsync(queue, TestMessages.Message(id), Cancellation)));

        // Assert
        (await transport.WaitingAsync(queue)).Should().Be(300);
    }

    [Fact]
    public async Task PublishAsync_DataIsAnEmptyJsonElement_ThrowsArgumentException()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();

        // Act
        var publish = () => transport.PublishAsync(queue, TestMessages.Message("1") with { Data = new JsonElement() }, Cancellation);

        // Assert
        await publish.Should().ThrowAsync<ArgumentException>().WithParameterName("message");
    }

    [Fact]
    public async Task PublishAsync_CancelledBeforehand_ThrowsOperationCanceledException()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // Act
        var publish = () => transport.PublishAsync(queue, TestMessages.Message("1"), cancelled.Token);

        // Assert
        await publish.Should().ThrowAsync<OperationCanceledException>();
    }
}
