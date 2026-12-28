using System.Text;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Endatix.Messaging.RabbitMQ.Tests;

[Collection(nameof(RabbitMqCollection))]
public sealed class DeadLetterAdminTests(RabbitMqFixture fixture)
{
    private static readonly byte[] _body = [0, 255, 1, .. "not json"u8];

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Redrive_DeadLetter_KeepsItsBodyAndPropertiesButNotItsCounts()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        await PublishDeadLetterAsync(transport, queue, new() { MessageId = "7", Headers = new Dictionary<string, object?> { ["app"] = "kept" } });

        // Act
        var moved = await transport.RedriveAsync(queue, Cancellation);

        // Assert
        moved.Should().Be(1);
        var message = await transport.TakeAsync(queue);
        message.Body.ToArray().Should().Equal(_body);
        message.BasicProperties.MessageId.Should().Be("7");
        Encoding.UTF8.GetString((byte[])message.BasicProperties.Headers!["app"]!).Should().Be("kept");
        message.BasicProperties.Headers.Should().NotContainKeys("x-delivery-count", "x-acquired-count");
        (await transport.CountAsync(queue, Cancellation)).Should().Be(0);
    }

    [Fact]
    public async Task Redrive_MessageWasCopiedToAnotherQueue_ReturnsToItsOwnQueueOnly()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        var sibling = await transport.DeclareAsync();
        await PublishDeadLetterAsync(transport, queue, new() { Headers = new Dictionary<string, object?> { ["CC"] = new List<object?> { sibling } } });
        await transport.TakeAsync(sibling);

        // Act
        await transport.RedriveAsync(queue, Cancellation);

        // Assert
        await transport.TakeAsync(queue);
        (await transport.WaitingAsync(sibling)).Should().Be(0);
    }

    [Fact]
    public async Task Redrive_MessagePublishedUnderAnotherUser_IsSentBack()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        await PublishDeadLetterAsync(transport, queue, new() { UserId = "rabbitmq" });

        // Act
        var moved = await transport.RedriveAsync(queue, Cancellation);

        // Assert
        moved.Should().Be(1);
    }

    [Fact]
    public async Task Redrive_QueueIsFull_KeepsTheDeadLettersItDidNotTake()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = TestMessages.NewQueue();
        var arguments = RabbitMqTestTransport.WorkQueueArguments(queue, deliveryLimit: 2);
        arguments["x-max-length"] = 1;
        await transport.DeclareAsync(queue, arguments, RabbitMqTestTransport.DeadLetterArguments());
        for (var i = 0; i < 5; i++)
        {
            await transport.PublishToQueueAsync($"{queue}.dlq", new BasicProperties(), _body);
        }

        // Act
        var redrive = () => transport.RedriveAsync(queue, Cancellation);

        // Assert
        await redrive.Should().ThrowAsync<PublishException>();
        var accepted = (int)await transport.WaitingAsync(queue);
        accepted.Should().BeInRange(1, 4);
        await TestMessages.UntilAsync(async () => await transport.CountAsync(queue, Cancellation) == 5 - accepted);
    }

    [Fact]
    public async Task Redrive_MessagesFailAgainMeanwhile_SendsEachBackOnce()
    {
        // Arrange
        const int DEAD_LETTERS = 20;
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        for (var i = 0; i < DEAD_LETTERS; i++)
        {
            await transport.PublishToQueueAsync($"{queue}.dlq", new(), _body);
        }
        await using var refusing = await transport.ConsumeAsync(new(queue, 5, TestMessages.Patience),
            (_, _) => Task.FromResult(Outcome.Done), Cancellation);

        // Act
        var moved = await transport.RedriveAsync(queue, Cancellation).WaitAsync(TestMessages.Patience, Cancellation);

        // Assert
        moved.Should().Be(DEAD_LETTERS);
        await TestMessages.UntilAsync(async () => await transport.CountAsync(queue, Cancellation) == DEAD_LETTERS);
    }

    private static async Task PublishDeadLetterAsync(RabbitMqTestTransport transport, string queue, BasicProperties properties)
    {
        await transport.PublishToQueueAsync(queue, properties, _body);
        await using var consumer = await transport.ConsumeAsync(new(queue, 1, TestMessages.Patience),
            (_, _) => Task.FromResult(Outcome.Done), Cancellation);
        await TestMessages.UntilAsync(async () => await transport.CountAsync(queue, Cancellation) == 1);
    }
}
