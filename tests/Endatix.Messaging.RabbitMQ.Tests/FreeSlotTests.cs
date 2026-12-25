using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Endatix.Messaging.RabbitMQ.Tests;

public sealed class FreeSlotTests
{
    [Fact]
    public async Task Run_LostChannelCannotBeClosed_SubscribesAgain()
    {
        // Arrange
        var reason = new ShutdownEventArgs(ShutdownInitiator.Peer, 541, "INTERNAL_ERROR");
        var lost = Substitute.For<IChannel>();
        lost.DisposeAsync().Returns(_ => ValueTask.FromException(new AlreadyClosedException(reason)));
        var subscribed = Subscribed(lost);
        var next = Substitute.For<IChannel>();
        var subscribedAgain = Subscribed(next);
        var consumer = await StartAsync(lost, next);

        // Act
        await (await subscribed.Task).HandleChannelShutdownAsync(lost, reason);

        // Assert
        await subscribedAgain.Task.WaitAsync(TestMessages.Patience, TestContext.Current.CancellationToken);
        await consumer.DisposeAsync();
    }

    [Fact]
    public async Task Dispose_BrokerNeverConfirmsTheNextSubscription_EndsWellWithinAHostShutdown()
    {
        // Arrange
        var reason = new ShutdownEventArgs(ShutdownInitiator.Peer, 541, "INTERNAL_ERROR");
        var lost = Substitute.For<IChannel>();
        var subscribed = Subscribed(lost);
        var silent = Substitute.For<IChannel>();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        silent.BasicConsumeAsync("queue", false, "", false, false, null, Arg.Any<IAsyncBasicConsumer>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                asked.SetResult();
                return new TaskCompletionSource<string>().Task;
            });
        silent.DisposeAsync().Returns(_ => new ValueTask(new TaskCompletionSource().Task));
        var consumer = await StartAsync(lost, silent);
        await (await subscribed.Task).HandleChannelShutdownAsync(lost, reason);
        await asked.Task.WaitAsync(TestMessages.Patience, TestContext.Current.CancellationToken);

        // Act
        var stop = Stopwatch.StartNew();
        await consumer.DisposeAsync().AsTask().WaitAsync(TestMessages.Patience, TestContext.Current.CancellationToken);

        // Assert
        stop.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    private static async Task<RunningConsumer> StartAsync(params IChannel[] channels)
    {
        var next = new Queue<IChannel>(channels);
        var subscriber = new QueueSubscriber(_ => Task.FromResult(next.Dequeue()), "queue", NullLogger.Instance);
        var handler = new HandlerCaller(new("queue", 1, TestMessages.Patience), (_, _) => Task.FromResult(Outcome.Done), NullLogger.Instance);
        var consumer = new RunningConsumer(1, _ => { });
        await consumer.StartAsync(subscriber, handler, TestContext.Current.CancellationToken);
        return consumer;
    }

    /// <summary>Completes with the consumer that subscribes on the channel, and answers its cancel as the broker does.</summary>
    private static TaskCompletionSource<IAsyncBasicConsumer> Subscribed(IChannel channel)
    {
        const string TAG = "tag";
        var subscribed = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.BasicConsumeAsync("queue", false, "", false, false, null, Arg.Any<IAsyncBasicConsumer>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                subscribed.SetResult(call.Arg<IAsyncBasicConsumer>());
                return TAG;
            });
        channel.BasicCancelAsync(TAG, false, Arg.Any<CancellationToken>())
            .Returns(async _ => await (await subscribed.Task).HandleBasicCancelOkAsync(TAG));
        return subscribed;
    }
}
