using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Endatix.Messaging.Tests;

public abstract partial class TransportContractTests
{
    protected abstract IMessageTransport Open();
    protected abstract IDeadLetterAdmin DeadLetters(IMessageTransport transport);
    protected static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private readonly string _topic = $"messages.{Guid.NewGuid():N}";
    private Subscription Subscriber(string name) => new($"{_topic}.{name}", [_topic], DeliveryLimit: 2);

    private Envelope Message() => new("event-42", _topic, """{"eventId":"42"}""",
        new Dictionary<string, string> { ["tenant-id"] = "7", ["traceparent"] = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01" });

    private sealed class Inbox
    {
        private readonly Channel<Envelope> _received = Channel.CreateUnbounded<Envelope>();

        public Task<Outcome> Accept(Envelope message, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _received.Writer.TryWrite(message);
            return Task.FromResult(Outcome.Ack);
        }

        public Task<Envelope> NextAsync() =>
            _received.Reader.ReadAsync(Cancellation).AsTask().WaitAsync(TimeSpan.FromSeconds(15), Cancellation);

        public async Task AssertQuietAsync()
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), Cancellation);
            Assert.False(_received.Reader.TryPeek(out var unexpected), $"Unexpected delivery: {unexpected}");
        }
    }

    [Fact]
    public async Task Publish_TwoBoundQueues_EachReceivesOneIntactCopy()
    {
        // Arrange
        await using var transport = Open();
        var first = Subscriber("one");
        var second = Subscriber("two");
        await transport.DeclareAsync([first, second], Cancellation);
        var left = new Inbox();
        var right = new Inbox();
        await using var a = await transport.ConsumeAsync(new(first.Queue, 1), left.Accept, Cancellation);
        await using var b = await transport.ConsumeAsync(new(second.Queue, 1), right.Accept, Cancellation);
        var message = Message();
        var marker = message with { MessageId = "next" };

        // Act
        await transport.PublishAsync(message, Cancellation);
        await transport.PublishAsync(marker, Cancellation);

        // Assert
        (await left.NextAsync()).Should().BeEquivalentTo(message);
        (await right.NextAsync()).Should().BeEquivalentTo(message);
        (await left.NextAsync()).MessageId.Should().Be(marker.MessageId);
        (await right.NextAsync()).MessageId.Should().Be(marker.MessageId);
    }

    [Fact]
    public async Task Publish_UnboundTopic_ThrowsUnroutableMessageException()
    {
        // Arrange
        await using var transport = Open();
        await transport.DeclareAsync([Subscriber("one")], Cancellation);
        var message = Message() with { Topic = $"{_topic}.missing" };

        // Act / Assert
        await Assert.ThrowsAsync<UnroutableMessageException>(() => transport.PublishAsync(message, Cancellation));
    }

    [Fact]
    public async Task Publish_SameMessageIdTwice_DeliversBothCopies()
    {
        // Arrange
        await using var transport = Open();
        var subscription = Subscriber("duplicates");
        await transport.DeclareAsync([subscription], Cancellation);
        var paused = new Inbox();
        var first = Message();
        var second = first with { Body = """{"eventId":"43"}""" };

        // Act
        await using (await transport.ConsumeAsync(new(subscription.Queue, 0), paused.Accept, Cancellation))
        {
            await transport.PublishAsync(first, Cancellation);
            await transport.PublishAsync(second, Cancellation);
            await paused.AssertQuietAsync();
        }
        var inbox = new Inbox();
        await using var consumer = await transport.ConsumeAsync(new(subscription.Queue, 1), inbox.Accept, Cancellation);

        // Assert
        Envelope[] received = [await inbox.NextAsync(), await inbox.NextAsync()];
        received.Should().BeEquivalentTo([first, second]);
        await inbox.AssertQuietAsync();
    }

    private static async Task WaitForDeadLetterAsync(IDeadLetterAdmin admin, string queue)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        while (await admin.CountAsync(queue, deadline.Token) == 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
        }
    }

    [Fact]
    public async Task Redrive_PoisonMessage_RestoresOriginalEnvelopeToItsQueue()
    {
        // Arrange
        await using var transport = Open();
        var subscription = Subscriber("poison");
        var sibling = Subscriber("healthy");
        await transport.DeclareAsync([subscription, sibling], Cancellation);
        var healthy = new Inbox();
        await using var siblingConsumer = await transport.ConsumeAsync(new(sibling.Queue, 1), healthy.Accept, Cancellation);
        var message = Message();
        var admin = DeadLetters(transport);
        await using (await transport.ConsumeAsync(new(subscription.Queue, 1), (_, _) => Task.FromResult(Outcome.DeadLetter), Cancellation))
        {
            await transport.PublishAsync(message, Cancellation);
            await WaitForDeadLetterAsync(admin, subscription.Queue);
        }
        (await healthy.NextAsync()).Should().BeEquivalentTo(message);
        var inbox = new Inbox();
        await using var consumer = await transport.ConsumeAsync(new(subscription.Queue, 1), inbox.Accept, Cancellation);

        // Act
        var moved = await admin.RedriveAsync(subscription.Queue, Cancellation);

        // Assert
        moved.Should().Be(1);
        (await inbox.NextAsync()).Should().BeEquivalentTo(message, options => options.Excluding(e => e.DeliveryCount));
        (await admin.CountAsync(subscription.Queue, Cancellation)).Should().Be(0);
        await healthy.AssertQuietAsync();
    }

    [Fact]
    public async Task Consume_Retry_DeadLettersAfterCountedRedeliveries()
    {
        // Arrange
        await using var transport = Open();
        var subscription = Subscriber("retry");
        await transport.DeclareAsync([subscription], Cancellation);
        var counts = new ConcurrentQueue<int>();
        await using var consumer = await transport.ConsumeAsync(new(subscription.Queue, 1), (message, _) =>
        {
            counts.Enqueue(message.DeliveryCount);
            return Task.FromResult(Outcome.Retry);
        }, Cancellation);

        // Act
        await transport.PublishAsync(Message(), Cancellation);
        var admin = DeadLetters(transport);
        await WaitForDeadLetterAsync(admin, subscription.Queue);

        // Assert
        counts.Should().Equal(0, 1, 2);
        (await admin.CountAsync(subscription.Queue, Cancellation)).Should().Be(1);
    }
}
