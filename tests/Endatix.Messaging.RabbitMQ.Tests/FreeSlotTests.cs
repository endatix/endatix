using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Endatix.Messaging.RabbitMQ.Tests;

public sealed class FreeSlotTests
{
    private static readonly ShutdownEventArgs _lost = new(ShutdownInitiator.Peer, 541, "INTERNAL_ERROR");

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Run_LostChannelCannotBeClosed_SubscribesAgain()
    {
        // Arrange
        var lost = Substitute.For<IChannel>();
        lost.DisposeAsync().Returns(_ => ValueTask.FromException(new AlreadyClosedException(_lost)));
        var subscribed = Subscribed(lost);
        var next = Substitute.For<IChannel>();
        var subscribedAgain = Subscribed(next);
        var consumer = await StartAsync(lost, next);

        // Act
        await (await subscribed.Task).HandleChannelShutdownAsync(lost, _lost);

        // Assert
        await subscribedAgain.Task.WaitAsync(TestMessages.Patience, Cancellation);
        await consumer.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_BrokerNeverConfirmsTheNextSubscription_EndsWellWithinAHostShutdown()
    {
        // Arrange
        var lost = Substitute.For<IChannel>();
        var subscribed = Subscribed(lost);
        var silent = Substitute.For<IChannel>();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        silent.BasicConsumeAsync("queue", false, "", false, false, Arg.Any<IDictionary<string, object?>?>(), Arg.Any<IAsyncBasicConsumer>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                asked.SetResult();
                return new TaskCompletionSource<string>().Task;
            });
        silent.DisposeAsync().Returns(_ => new ValueTask(new TaskCompletionSource().Task));
        var consumer = await StartAsync(lost, silent);
        await (await subscribed.Task).HandleChannelShutdownAsync(lost, _lost);
        await asked.Task.WaitAsync(TestMessages.Patience, Cancellation);

        // Act
        var stop = Stopwatch.StartNew();
        await consumer.DisposeAsync().AsTask().WaitAsync(TestMessages.Patience, Cancellation);

        // Assert
        stop.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Run_SubscribingFailsSeveralTimes_KeepsTrying()
    {
        // Arrange
        var lost = Substitute.For<IChannel>();
        var subscribed = Subscribed(lost);
        var next = Substitute.For<IChannel>();
        var subscribedAgain = Subscribed(next);
        var attempts = 0;
        var consumer = await StartAsync(() => ++attempts switch
        {
            1 => lost,
            < 5 => throw new IOException("The broker is away."),
            _ => next
        });

        // Act
        await (await subscribed.Task).HandleChannelShutdownAsync(lost, _lost);

        // Assert
        await subscribedAgain.Task.WaitAsync(TestMessages.Patience, Cancellation);
        attempts.Should().Be(5);
        await consumer.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_SubscriptionIsConfirmedDuringTheStop_ReturnsItsMessageUncounted()
    {
        // Arrange
        var lost = Substitute.For<IChannel>();
        var subscribed = Subscribed(lost);
        var next = Substitute.For<IChannel>();
        var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscribing = Subscribed(next, confirmed.Task);
        var consumer = await StartAsync(lost, next);
        await (await subscribed.Task).HandleChannelShutdownAsync(lost, _lost);
        var reader = await subscribing.Task.WaitAsync(TestMessages.Patience, Cancellation);

        // Act
        var stopping = consumer.DisposeAsync();
        await reader.HandleBasicDeliverAsync("tag", 7, false, "", "queue", new BasicProperties(), TestMessages.Body("1"), Cancellation);
        confirmed.SetResult();
        await stopping;

        // Assert
        await next.Received(1).BasicNackAsync(7, false, true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Dispose_ChannelIsAlreadyClosed_DoesNotAskTheBrokerToCancel()
    {
        // Arrange
        var closed = Substitute.For<IChannel>();
        Subscribed(closed);
        closed.IsOpen.Returns(false);
        var consumer = await StartAsync(closed);

        // Act
        await consumer.DisposeAsync();

        // Assert
        await closed.DidNotReceiveWithAnyArgs().BasicCancelAsync("", false, Cancellation);
    }

    private static Task<RunningConsumer> StartAsync(params IChannel[] channels)
    {
        var next = new Queue<IChannel>(channels);
        return StartAsync(next.Dequeue);
    }

    private static async Task<RunningConsumer> StartAsync(Func<IChannel> openChannel)
    {
        var subscription = new Subscription("queue", 1, TestMessages.Patience);
        var subscriber = new QueueSubscriber(_ => Task.Run(openChannel), subscription, NullLogger.Instance);
        var handler = new HandlerCaller(subscription, (_, _) => Task.FromResult(Outcome.Done), NullLogger.Instance);
        var consumer = new RunningConsumer(1, _ => { });
        await consumer.StartAsync(subscriber, handler, Cancellation);
        return consumer;
    }

    /// <summary>Completes with the consumer that subscribes on the channel, and answers its cancel as the broker does.</summary>
    private static TaskCompletionSource<IAsyncBasicConsumer> Subscribed(IChannel channel, Task? confirmed = null)
    {
        const string TAG = "tag";
        var subscribed = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.IsOpen.Returns(true);
        channel.BasicConsumeAsync("queue", false, "", false, false, Arg.Any<IDictionary<string, object?>?>(), Arg.Any<IAsyncBasicConsumer>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                subscribed.SetResult(call.Arg<IAsyncBasicConsumer>());
                await (confirmed ?? Task.CompletedTask);
                return TAG;
            });
        channel.BasicCancelAsync(TAG, false, Arg.Any<CancellationToken>())
            .Returns(async _ => await (await subscribed.Task).HandleBasicCancelOkAsync(TAG));
        return subscribed;
    }
}
