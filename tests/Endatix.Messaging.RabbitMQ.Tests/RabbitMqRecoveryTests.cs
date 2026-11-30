using System.Threading.Channels;
using Endatix.Messaging.RabbitMQ;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Endatix.Messaging.Tests;

[Collection(nameof(RabbitMqFixture))]
public sealed class RabbitMqRecoveryTests(RabbitMqFixture fixture)
{
    private readonly Subscription _queue = new($"recovery-{Guid.NewGuid():N}", ["recovery"]);
    private readonly Channel<string> _seen = Channel.CreateUnbounded<string>();

    [Fact]
    public async Task Consume_PeerClosesChannel_SameRegistrationResumes()
    {
        // Arrange: keep a reference to the real consumer channel for fault injection.
        using var limit = Deadline();
        var token = limit.Token;
        await using var relay = new RabbitMqTransport(fixture.Endpoint, management: fixture.Management);
        await relay.DeclareAsync([_queue], token);
        await using var broker = await new ConnectionFactory { Uri = fixture.Endpoint }.CreateConnectionAsync(token);
        var first = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = CaptureChannel(broker, first);
        await using var registration = new RabbitMqConsumer(connection, new(_queue.Queue, 1), new(Receive, TimeSpan.FromSeconds(5)));
        await registration.StartAsync(token);

        // Act: an absent queue on a passive declare closes only this channel.
        var channel = await first.Task.WaitAsync(token);
        await Assert.ThrowsAsync<OperationInterruptedException>(() => channel.QueueDeclarePassiveAsync("absent-" + _queue.Queue, token));

        // Assert
        Assert.True(broker.IsOpen);
        await AssertSingleConsumerAsync(relay, token);
    }

    [Fact]
    public async Task Consume_BrokerRestarts_LiveRegistrationReceivesAgain()
    {
        // Arrange
        using var limit = Deadline();
        var token = limit.Token;
        await using var relay = new RabbitMqTransport(fixture.Endpoint, management: fixture.Management);
        await relay.DeclareAsync([_queue], token);
        await using var worker = new RabbitMqTransport(fixture.Endpoint);
        await using var registration = await worker.ConsumeAsync(new(_queue.Queue, 1), Receive, token);
        await AssertSingleConsumerAsync(relay, token);

        // Act: restart the broker application in-place so the worker's AMQP endpoint is stable.
        var stopped = await fixture.Broker.ExecAsync(["rabbitmqctl", "stop_app"], token);
        Assert.Equal(0, stopped.ExitCode);
        var started = await fixture.Broker.ExecAsync(["rabbitmqctl", "start_app"], token);
        Assert.Equal(0, started.ExitCode);

        // Assert
        await using var sender = new RabbitMqTransport(fixture.Endpoint);
        await AssertSingleConsumerAsync(sender, token);
    }

    private static IConnection CaptureChannel(IConnection broker, TaskCompletionSource<IChannel> first)
    {
        var capture = Substitute.For<IConnection>();
        capture.IsOpen.Returns(_ => broker.IsOpen);
        capture.CreateChannelAsync(Arg.Any<CreateChannelOptions>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var channel = await broker.CreateChannelAsync(call.Arg<CreateChannelOptions>(), call.Arg<CancellationToken>());
            first.TrySetResult(channel);
            return channel;
        });
        return capture;
    }

    private static CancellationTokenSource Deadline()
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        return limit;
    }

    private Task<Outcome> Receive(Envelope message, CancellationToken token)
    {
        _seen.Writer.TryWrite(message.MessageId);
        return Task.FromResult(Outcome.Ack);
    }

    private async Task AssertSingleConsumerAsync(IMessagePublisher sender, CancellationToken token)
    {
        // Prefetch is one: receiving the second marker also proves the first delivery was settled.
        for (var i = 0; i < 2; i++)
        {
            var marker = Guid.NewGuid().ToString();
            await sender.PublishAsync(new(marker, "recovery", marker, new Dictionary<string, string>()), token);
            Assert.Equal(marker, await _seen.Reader.ReadAsync(token));
        }
        await using var observer = await new ConnectionFactory { Uri = fixture.Endpoint }.CreateConnectionAsync(token);
        await using var channel = await observer.CreateChannelAsync(cancellationToken: token);
        Assert.Equal(1u, await channel.ConsumerCountAsync(_queue.Queue, token));
    }
}
