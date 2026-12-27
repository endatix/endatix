using System.Text;
using Endatix.Contracts.Events;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Endatix.Messaging.RabbitMQ.Tests;

[Collection(nameof(RabbitMqCollection))]
public sealed class ConsumerTests(RabbitMqFixture fixture)
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static Subscription Reading(string queue, int freeSlots = 1) => new(queue, freeSlots, TestMessages.Patience);

    [Fact]
    public async Task Consume_SubmissionUpdatedMessage_ReadsItsData()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        var body = await File.ReadAllBytesAsync(
            Path.Combine(AppContext.BaseDirectory, "submission.updated.v1.example.json"), Cancellation);
        var read = new TaskCompletionSource<SubmissionUpdatedV1>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var consumer = await transport.ConsumeAsync(Reading(queue), (delivery, _) =>
        {
            read.TrySetResult(delivery.Message.ReadData<SubmissionUpdatedV1>("submission.updated", 1, EventJson.Options));
            return Task.FromResult(Outcome.Done);
        }, Cancellation);

        // Act
        await transport.PublishRawAsync(queue, body, Cancellation);
        var data = await read.Task.WaitAsync(TestMessages.Patience, Cancellation);

        // Assert
        data.FormId.Should().Be("1462938475610112345");
        data.SubmissionId.Should().Be("1462938475610112678");
        data.Changes.Should().HaveCount(2);
    }

    public static TheoryData<string, Func<Task<Outcome>>, string> Refusals => new()
    {
        { """{"specversion":"1.0","id":"1","source":"/tests","type":"t","data":{"name":"private"}}""",
            () => Task.FromResult(Outcome.GiveUp("Not ours.")), "Gave up the message 1 from the queue * Not ours." },
        { """{"specversion":"1.0","id":"1","source":"/tests","type":"t","data":{"name":"private"}}""",
            () => throw new InvalidMessageException("Unknown version.", new FormatException("private")),
            "Gave up the message 1 from the queue * Unknown version." },
        { """{"specversion":"1.0","id":"1",private""",
            () => Task.FromResult(Outcome.Done), "Gave up a message from the queue * The message is not a CloudEvent*" }
    };

    [Theory]
    [MemberData(nameof(Refusals), DisableDiscoveryEnumeration = true)]
    public async Task Consume_MessageIsGivenUp_LogsTheReasonWithoutTheBody(string body, Func<Task<Outcome>> refuse, string expected)
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var transport = fixture.Open(logs);
        var queue = await transport.DeclareAsync();
        await using var consumer = await transport.ConsumeAsync(Reading(queue), (_, _) => refuse(), Cancellation);

        // Act
        await transport.PublishRawAsync(queue, Encoding.UTF8.GetBytes(body), Cancellation);
        await TestMessages.UntilAsync(async () => await transport.CountAsync(queue, Cancellation) == 1);

        // Assert
        logs.Text.Should().Match($"*{expected}*");
        logs.Text.Should().NotContain("private");
    }

    [Fact]
    public async Task Dispose_SeveralHandlersRunning_ReturnsEveryMessageUncounted()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync(deliveryLimit: 0);
        string[] ids = ["1", "2", "3", "4", "5"];
        await transport.PublishIdsAsync(queue, ids);
        var stopped = new HeldHandler();
        var consumer = await transport.ConsumeAsync(Reading(queue, freeSlots: 3), stopped.HandleAsync, Cancellation);
        await stopped.NextAsync(3);

        // Act
        await consumer.DisposeAsync();

        // Assert
        var next = new HeldHandler();
        next.Release.SetResult();
        await using var replacement = await transport.ConsumeAsync(Reading(queue), next.HandleAsync, Cancellation);
        var deliveries = await next.NextAsync(ids.Length);
        deliveries.Select(delivery => delivery.Message.Id).Should().BeEquivalentTo(ids);
        deliveries.Should().OnlyContain(delivery => delivery.DeliveryCount == 0);
        (await transport.CountAsync(queue, Cancellation)).Should().Be(0);
    }

    [Fact]
    public async Task Dispose_WhileMessagesArrive_ReturnsThemUncounted()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync(deliveryLimit: 0);
        string[] ids = ["1", "2", "3", "4", "5"];
        await transport.PublishIdsAsync(queue, ids);

        // Act
        for (var i = 0; i < 20; i++)
        {
            var consumer = await transport.ConsumeAsync(Reading(queue, freeSlots: 3), new HeldHandler().HandleAsync, Cancellation);
            await consumer.DisposeAsync();
        }

        // Assert
        await TestMessages.UntilAsync(async () => await transport.WaitingAsync(queue) == ids.Length);
        (await transport.CountAsync(queue, Cancellation)).Should().Be(0);
    }

    [Fact]
    public async Task BasicConsume_ConsumerTimeoutPasses_BrokerTakesTheMessageBackUncounted()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync(deliveryLimit: 0);
        await transport.PublishIdsAsync(queue, "1");
        await using var connection = await fixture.ConnectAsOwnerAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: Cancellation);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverAnswers = new AsyncEventingBasicConsumer(channel);
        neverAnswers.ReceivedAsync += (_, _) =>
        {
            delivered.TrySetResult();
            return Task.CompletedTask;
        };

        // Act
        await channel.BasicConsumeAsync(queue, autoAck: false, consumerTag: "", noLocal: false, exclusive: false,
            new Dictionary<string, object?> { ["x-consumer-timeout"] = 1000 }, neverAnswers, Cancellation);
        await delivered.Task.WaitAsync(TestMessages.Patience, Cancellation);
        var returned = await transport.TakeAsync(queue);

        // Assert
        (returned.BasicProperties.Headers ?? new Dictionary<string, object?>()).Should().NotContainKey("x-delivery-count");
        (await transport.CountAsync(queue, Cancellation)).Should().Be(0);
    }

    [Fact]
    public async Task Consume_LongestHandlerDeadline_BrokerAcceptsTheSubscription()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        var handler = new HeldHandler();
        handler.Release.SetResult();

        // Act
        await using var consumer = await transport.ConsumeAsync(new(queue, 1, TimeSpan.FromMilliseconds(int.MaxValue)), handler.HandleAsync,
            Cancellation);
        await transport.PublishIdsAsync(queue, "1");

        // Assert
        (await handler.NextAsync()).Message.Id.Should().Be("1");
    }

    [Fact]
    public async Task Dispose_CalledTwice_StopsOnce()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        var consumer = await transport.ConsumeAsync(Reading(queue), new HeldHandler().HandleAsync, Cancellation);

        // Act
        await consumer.DisposeAsync();
        var again = async () => await consumer.DisposeAsync();

        // Assert
        await again.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Dispose_WholeTransportWhileAHandlerRuns_ReturnsTheMessageUncounted()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync(deliveryLimit: 0);
        await transport.PublishIdsAsync(queue, "1");
        var held = new HeldHandler();
        var stopping = fixture.Open();
        await stopping.ConsumeAsync(Reading(queue), held.HandleAsync, Cancellation);
        await held.NextAsync();

        // Act
        await stopping.DisposeAsync();

        // Assert
        var message = await transport.TakeAsync(queue);
        message.Body.ToArray().Should().Equal(TestMessages.Body("1"));
        (await transport.CountAsync(queue, Cancellation)).Should().Be(0);
    }

    [Fact]
    public async Task Consume_CancellationCallbackBlocks_StillReturnsTheMessageAtTheDeadline()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        await transport.PublishIdsAsync(queue, "1");
        using var unblock = new ManualResetEventSlim();
        var subscription = new Subscription(queue, 1, TimeSpan.FromMilliseconds(200));

        // Act
        await using var blocked = await transport.ConsumeAsync(subscription, async (_, cancellationToken) =>
        {
            await using var callback = cancellationToken.Register(() => unblock.Wait(TestMessages.Patience, CancellationToken.None));
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Outcome.Done;
        }, Cancellation);

        // Assert
        var other = new HeldHandler();
        other.Release.SetResult();
        await using var free = await transport.ConsumeAsync(Reading(queue), other.HandleAsync, Cancellation);
        (await other.NextAsync()).DeliveryCount.Should().Be(1);
        unblock.IsSet.Should().BeFalse();
        unblock.Set();
    }

    [Fact]
    public async Task Consume_DeadlineLongerThanATimerCanWait_RefusesToStart()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        var subscription = new Subscription(queue, 1, TimeSpan.MaxValue);

        // Act
        var start = () => transport.ConsumeAsync(subscription, new HeldHandler().HandleAsync, Cancellation);

        // Assert
        await start.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Consume_HandlerAnswersNothing_CountsAsAFailedDelivery()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync(deliveryLimit: 0);
        await using var consumer = await transport.ConsumeAsync(Reading(queue), (_, _) => Task.FromResult<Outcome>(null!), Cancellation);

        // Act
        await transport.PublishIdsAsync(queue, "1");

        // Assert
        await TestMessages.UntilAsync(async () => await transport.CountAsync(queue, Cancellation) == 1);
    }

    [Fact]
    public async Task Consume_QueueDeletedAndCreatedAgain_ReceivesAgain()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        var handler = new HeldHandler();
        handler.Release.SetResult();
        await using var consumer = await transport.ConsumeAsync(Reading(queue), handler.HandleAsync, Cancellation);
        var owner = await transport.OwnerAsync();

        // Act
        await owner.QueueDeleteAsync(queue, cancellationToken: Cancellation);
        await transport.EnsureAsync(new QueueDefinition(queue, 2), Cancellation);
        await transport.PublishIdsAsync(queue, "1");

        // Assert
        (await handler.NextAsync()).Message.Id.Should().Be("1");
    }

    [Fact]
    public async Task Consume_StartFailsHalfway_LeavesNoSubscriptionBehind()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        // The broker allows 256 channels on a connection by default in 4.4, the version these tests run (2047 in 4.3).
        var tooMany = Reading(queue, freeSlots: 257);

        // Act
        var start = () => transport.ConsumeAsync(tooMany, new HeldHandler().HandleAsync, Cancellation);

        // Assert
        await start.Should().ThrowAsync<Exception>();
        (await (await transport.OwnerAsync()).ConsumerCountAsync(queue, Cancellation)).Should().Be(0);
    }
}
