using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;

namespace Endatix.Messaging.Tests;

/// <summary>What every transport must do. A transport's test class derives from this one.</summary>
public abstract partial class TransportContractTests
{
    private const int DELIVERY_LIMIT = 2;
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(15);

    private readonly string _name = $"messages.{Guid.NewGuid():N}";

    protected abstract ITestTransport Open();
    protected static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Publish_TwoQueues_EachReceivesOneIntactCopy()
    {
        // Arrange
        await using var transport = Open();
        var first = Queue("one");
        var second = Queue("two");
        await transport.EnsureAsync(first, Cancellation);
        await transport.EnsureAsync(second, Cancellation);
        var left = new Inbox();
        var right = new Inbox();
        await using var a = await transport.ConsumeAsync(Reading(first), left.Accept, Cancellation);
        await using var b = await transport.ConsumeAsync(Reading(second), right.Accept, Cancellation);
        var message = Message();
        var marker = message with { Id = "next" };

        // Act
        await PublishAsync(transport, first, message);
        await PublishAsync(transport, second, message);
        await PublishAsync(transport, first, marker);
        await PublishAsync(transport, second, marker);

        // Assert
        AssertFirstDelivery(await left.NextAsync(), message);
        AssertFirstDelivery(await right.NextAsync(), message);
        AssertFirstDelivery(await left.NextAsync(), marker);
        AssertFirstDelivery(await right.NextAsync(), marker);
    }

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
    public async Task Publish_QueueNameLongerThan255Bytes_ThrowsArgumentException()
    {
        // Arrange
        await using var transport = Open();

        // Act
        var publish = () => transport.PublishAsync(new string('q', 256), Message(), Cancellation);

        // Assert
        await publish.Should().ThrowExactlyAsync<ArgumentException>().WithParameterName("queue");
    }

    [Fact]
    public async Task Ensure_SameDefinitionTwice_KeepsTheMessagesInTheQueue()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("twice");
        await transport.EnsureAsync(queue, Cancellation);
        var message = Message();
        await PublishAsync(transport, queue, message);

        // Act
        await transport.EnsureAsync(queue, Cancellation);

        // Assert
        AssertFirstDelivery(await ReceiveAsync(transport, queue), message);
    }

    [Fact]
    public async Task Ensure_QueueExistsWithAnotherDeliveryLimit_ThrowsInvalidOperationException()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("limit");
        await transport.EnsureAsync(queue, Cancellation);

        // Act
        var ensure = () => transport.EnsureAsync(new QueueDefinition(queue.Name, DELIVERY_LIMIT + 1), Cancellation);

        // Assert
        await ensure.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*'{queue.Name}'*");
    }

    [Fact]
    public async Task Publish_SameMessageIdTwice_DeliversBothCopies()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("duplicates");
        await transport.EnsureAsync(queue, Cancellation);
        var first = Message();
        var second = first with { Data = Json("""{"eventId":"43"}""") };

        // Act
        await PublishAsync(transport, queue, first);
        await PublishAsync(transport, queue, second);
        var inbox = new Inbox();
        await using var consumer = await transport.ConsumeAsync(Reading(queue), inbox.Accept, Cancellation);

        // Assert
        string[] received = [Text((await inbox.NextAsync()).Message), Text((await inbox.NextAsync()).Message)];
        received.Should().BeEquivalentTo([Text(first), Text(second)]);
        await inbox.AssertQuietAsync();
    }

    [Fact]
    public async Task Consume_NoFreeSlots_LeavesTheMessageInTheQueue()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("paused");
        await transport.EnsureAsync(queue, Cancellation);
        var message = Message();
        var paused = new Inbox();

        // Act
        await using (await transport.ConsumeAsync(Reading(queue, freeSlots: 0), paused.Accept, Cancellation))
        {
            await PublishAsync(transport, queue, message);
            await paused.AssertQuietAsync();
        }

        // Assert
        AssertFirstDelivery(await ReceiveAsync(transport, queue), message);
    }

    [Fact]
    public async Task Consume_TwoSlotsTaken_LeavesTheNextMessageToAnotherConsumer()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("slots");
        await transport.EnsureAsync(queue, Cancellation);
        var release = new TaskCompletionSource();
        var busy = new Inbox(release.Task);
        // Longer than the wait for a delivery, so a redelivery cannot pass for the next message.
        var subscription = new Subscription(queue.Name, 2, _patience * 2);
        await using var holding = await transport.ConsumeAsync(subscription, busy.Accept, Cancellation);
        CloudEvent[] messages = [Message(), Message() with { Id = "second" }, Message() with { Id = "third" }];
        foreach (var message in messages)
        {
            await PublishAsync(transport, queue, message);
        }
        string[] held = [(await busy.NextAsync()).Message.Id, (await busy.NextAsync()).Message.Id];

        // Act
        var next = await ReceiveAsync(transport, queue);

        // Assert
        held.Append(next.Message.Id).Should().BeEquivalentTo(messages.Select(message => message.Id));
        release.SetResult();
    }

    public static TheoryData<string, Func<CancellationToken, Task<Outcome>>> FailingHandlers => new()
    {
        { "answers try again", _ => Task.FromResult(Outcome.TryAgain) },
        { "throws", _ => throw new InvalidOperationException("The test handler fails.") },
        { "stops at its deadline", async deadline =>
            {
                await Task.Delay(Timeout.Infinite, deadline);
                return Outcome.Done;
            }
        }
    };

    [Theory]
    [MemberData(nameof(FailingHandlers), DisableDiscoveryEnumeration = true)]
    public async Task Consume_HandlerFails_DeadLettersAfterCountedRedeliveries(string failure,
        Func<CancellationToken, Task<Outcome>> fail)
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("retry");
        await transport.EnsureAsync(queue, Cancellation);
        var counts = new ConcurrentQueue<int>();
        var subscription = new Subscription(queue.Name, 1, TimeSpan.FromMilliseconds(200));
        await using var consumer = await transport.ConsumeAsync(subscription, (delivery, deadline) =>
        {
            counts.Enqueue(delivery.DeliveryCount);
            return fail(deadline);
        }, Cancellation);

        // Act
        await PublishAsync(transport, queue, Message());
        await WaitForDeadLetterAsync(transport, queue);

        // Assert
        counts.Should().Equal([0, 1, 2], $"a handler that {failure} gets the message again until the limit");
        (await transport.CountAsync(queue.Name, Cancellation)).Should().Be(1);
    }

    public static TheoryData<string, Func<Task<Outcome>>> RefusingHandlers => new()
    {
        { "answers give up", () => Task.FromResult(Outcome.GiveUp("The test gives up.")) },
        { "finds the message invalid", () => throw new InvalidMessageException("Unknown version.") }
    };

    [Theory]
    [MemberData(nameof(RefusingHandlers), DisableDiscoveryEnumeration = true)]
    public async Task Consume_HandlerRefusesTheMessage_DeadLettersWithoutRedelivery(string refusal, Func<Task<Outcome>> refuse)
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("invalid");
        await transport.EnsureAsync(queue, Cancellation);
        var calls = 0;
        await using var consumer = await transport.ConsumeAsync(Reading(queue), (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return refuse();
        }, Cancellation);

        // Act
        await PublishAsync(transport, queue, Message());
        await WaitForDeadLetterAsync(transport, queue);

        // Assert
        calls.Should().Be(1, $"a handler that {refusal} does not get the message again");
    }

    [Fact]
    public async Task Consume_BodyIsNotACloudEvent_DeadLettersWithoutCallingTheHandler()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("malformed");
        await transport.EnsureAsync(queue, Cancellation);
        var inbox = new Inbox();
        await using var consumer = await transport.ConsumeAsync(Reading(queue), inbox.Accept, Cancellation);

        // Act
        await transport.PublishRawAsync(queue.Name, "not json"u8.ToArray(), Cancellation);
        await WaitForDeadLetterAsync(transport, queue);

        // Assert
        await inbox.AssertQuietAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dispose_DeliveryInFlightAtTheLimit_ReturnsItToTheQueue(bool handlerThrowsOnCancellation)
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("stopping");
        await transport.EnsureAsync(queue, Cancellation);
        var message = Message();
        var held = new TaskCompletionSource<CancellationToken>();
        var consumer = await transport.ConsumeAsync(Reading(queue), async (delivery, stopping) =>
        {
            if (delivery.DeliveryCount < DELIVERY_LIMIT)
            {
                return Outcome.TryAgain;
            }
            held.SetResult(stopping);
            var cancelled = Task.Delay(Timeout.Infinite, stopping);
            await (handlerThrowsOnCancellation ? cancelled : cancelled.ContinueWith(_ => { }, TaskScheduler.Default));
            return Outcome.TryAgain;
        }, Cancellation);
        await PublishAsync(transport, queue, message);
        var handlerToken = await held.Task.WaitAsync(_patience, Cancellation);

        // Act
        await consumer.DisposeAsync();

        // Assert
        handlerToken.IsCancellationRequested.Should().BeTrue();
        Text((await ReceiveAsync(transport, queue)).Message).Should().Be(Text(message));
        (await transport.CountAsync(queue.Name, Cancellation)).Should().Be(0);
    }

    [Fact]
    public async Task Consume_StartTokenCancelledLater_KeepsReceiving()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("started");
        await transport.EnsureAsync(queue, Cancellation);
        var inbox = new Inbox();
        using var starting = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        await using var consumer = await transport.ConsumeAsync(Reading(queue), inbox.Accept, starting.Token);
        var message = Message();

        // Act
        await starting.CancelAsync();
        await PublishAsync(transport, queue, message);

        // Assert
        AssertFirstDelivery(await inbox.NextAsync(), message);
    }

    [Fact]
    public async Task Redrive_DeadLetter_ReturnsTheOriginalMessageToItsQueueOnly()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("poison");
        var sibling = Queue("healthy");
        await transport.EnsureAsync(queue, Cancellation);
        await transport.EnsureAsync(sibling, Cancellation);
        var healthy = new Inbox();
        await using var siblingConsumer = await transport.ConsumeAsync(Reading(sibling), healthy.Accept, Cancellation);
        var message = Message();
        await PublishAsync(transport, sibling, message);
        await ExhaustDeliveriesAsync(transport, queue, message);
        AssertFirstDelivery(await healthy.NextAsync(), message);

        // Act
        var moved = await transport.RedriveAsync(queue.Name, Cancellation);

        // Assert
        moved.Should().Be(1);
        AssertFirstDelivery(await ReceiveAsync(transport, queue), message);
        (await transport.CountAsync(queue.Name, Cancellation)).Should().Be(0);
        await healthy.AssertQuietAsync();
    }

    private QueueDefinition Queue(string name) => new($"{_name}.{name}", DELIVERY_LIMIT);

    private static Subscription Reading(QueueDefinition queue, int freeSlots = 1) => new(queue.Name, freeSlots, TimeSpan.FromSeconds(10));

    private CloudEvent Message() => new()
    {
        Id = "event-42",
        Source = "/endatix/tests",
        Type = _name,
        TenantId = "7",
        TraceParent = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
        Data = Json("""{"eventId":"42"}""")
    };

    private static JsonElement Json(string json) => JsonElement.Parse(json);

    private static string Text(CloudEvent message) => JsonSerializer.Serialize(message);

    private static void AssertFirstDelivery(Delivery delivery, CloudEvent message)
    {
        Text(delivery.Message).Should().Be(Text(message));
        delivery.DeliveryCount.Should().Be(0);
    }

    private static Task PublishAsync(ITestTransport transport, QueueDefinition queue, CloudEvent message) =>
        transport.PublishAsync(queue.Name, message, Cancellation);

    private static async Task<Delivery> ReceiveAsync(ITestTransport transport, QueueDefinition queue)
    {
        var inbox = new Inbox();
        await using var consumer = await transport.ConsumeAsync(Reading(queue), inbox.Accept, Cancellation);
        return await inbox.NextAsync();
    }

    private static async Task ExhaustDeliveriesAsync(ITestTransport transport, QueueDefinition queue, CloudEvent message)
    {
        await using var consumer = await transport.ConsumeAsync(Reading(queue),
            (_, _) => Task.FromResult(Outcome.TryAgain), Cancellation);
        await PublishAsync(transport, queue, message);
        await WaitForDeadLetterAsync(transport, queue);
    }

    private static async Task WaitForDeadLetterAsync(ITestTransport transport, QueueDefinition queue)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        deadline.CancelAfter(_patience);
        while (await transport.CountAsync(queue.Name, deadline.Token) == 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
        }
    }

    /// <summary>Records each delivery, then answers done once <paramref name="release"/> completes.</summary>
    private sealed class Inbox(Task? release = null)
    {
        private readonly Channel<Delivery> _received = Channel.CreateUnbounded<Delivery>();

        public async Task<Outcome> Accept(Delivery delivery, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _received.Writer.TryWrite(delivery);
            await (release ?? Task.CompletedTask);
            return Outcome.Done;
        }

        public Task<Delivery> NextAsync() =>
            _received.Reader.ReadAsync(Cancellation).AsTask().WaitAsync(_patience, Cancellation);

        public async Task AssertQuietAsync()
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), Cancellation);
            _received.Reader.TryPeek(out var unexpected).Should().BeFalse($"nothing more should arrive, but got {unexpected}");
        }
    }
}
