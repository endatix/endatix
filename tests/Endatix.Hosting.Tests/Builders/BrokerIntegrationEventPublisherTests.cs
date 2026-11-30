using System.Diagnostics;
using Endatix.Hosting.Outbox;
using Endatix.Messaging;
using Endatix.Outbox.Engine;

namespace Endatix.Hosting.Tests.Builders;

public sealed class BrokerIntegrationEventPublisherTests
{
    [Fact]
    public async Task PublishAsync_TwoSubscribers_WaitsForOneIdOnlyPublish()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        var confirm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = Substitute.For<IMessagePublisher>();
        var message = Message();
        Envelope? sent = null;
        transport.PublishAsync(Arg.Do<Envelope>(delivery => sent = delivery), token).Returns(confirm.Task);
        var publisher = Publisher(transport, verified: true);

        // Act
        var pending = publisher.PublishAsync(message, token);
        Assert.False(pending.IsCompleted);
        confirm.SetResult();
        await pending;

        // Assert
        await transport.Received(1).PublishAsync(Arg.Any<Envelope>(), token);
        Assert.NotNull(sent);
        Assert.Equal(("47", "event.test", "47", "12"), (sent.MessageId, sent.Topic, sent.Body, sent.Headers["tenant"]));
        Assert.True(ActivityContext.TryParse(sent.Headers["traceparent"], null, out var trace));
        Assert.Equal(message.TraceId, trace.TraceId.ToString());
    }

    [Fact]
    public async Task PublishAsync_UnverifiedRelay_RefusesBeforeCallingTransport()
    {
        var token = TestContext.Current.CancellationToken;
        var transport = Substitute.For<IMessagePublisher>();
        var publisher = Publisher(transport, verified: false);

        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(Message(), token));

        await transport.DidNotReceive().PublishAsync(Arg.Any<Envelope>(), token);
    }

    [Fact]
    public async Task PublishAsync_TopicAbsentLocally_StillPublishesForNewBindings()
    {
        var token = TestContext.Current.CancellationToken;
        var transport = Substitute.For<IMessagePublisher>();
        var publisher = Publisher(transport, verified: true);
        var message = Message();
        message.EventType.Returns("new.event");

        await publisher.PublishAsync(message, token);

        await transport.Received(1).PublishAsync(Arg.Is<Envelope>(sent => sent.Topic == "new.event"), token);
    }

    [Theory]
    [InlineData("event.test", true)]
    [InlineData("unsubscribed", false)]
    public async Task PublishAsync_BrokerReturnsUnroutable_RefusesOnlyWhenBindingExpected(string topic, bool expected)
    {
        var token = TestContext.Current.CancellationToken;
        var transport = Substitute.For<IMessagePublisher>();
        transport.PublishAsync(Arg.Any<Envelope>(), token).Returns(Task.FromException(new UnroutableMessageException(topic)));
        var message = Message();
        message.EventType.Returns(topic);

        var failure = await Record.ExceptionAsync(() => Publisher(transport, verified: true).PublishAsync(message, token));

        Assert.Equal(expected, failure is UnroutableMessageException);
        Assert.Equal(!expected, failure is null);
    }

    private static BrokerIntegrationEventPublisher Publisher(IMessagePublisher transport, bool verified)
    {
        var topology = Substitute.For<IMessageTopology>();
        topology.All.Returns([new Subscription("a", ["event.test"]), new Subscription("b", ["event.test"])]);
        return new(transport, topology, new() { Verified = verified });
    }

    private static IOutboxMessage Message()
    {
        var message = Substitute.For<IOutboxMessage>();
        message.Id.Returns(47L);
        message.TenantId.Returns(12L);
        message.EventType.Returns("event.test");
        message.Payload.Returns("""{"data":"kept on the row"}""");
        message.TraceId.Returns("7bcbe35981334fb28e1e843fb766531c");
        return message;
    }
}
