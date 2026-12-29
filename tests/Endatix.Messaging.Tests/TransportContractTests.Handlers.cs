using System.Diagnostics;

namespace Endatix.Messaging.Tests;

public abstract partial class TransportContractTests
{
    [Fact]
    public async Task Consume_HandlerIgnoresItsDeadline_KeepsItsFreeSlotUntilItEnds()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("overrun");
        await transport.CreateQueueAsync(queue, Cancellation);
        var release = new TaskCompletionSource();
        var overrun = new Inbox(release.Task);
        var subscription = new Subscription(queue.Name, 1, TimeSpan.FromMilliseconds(200));
        await using var overrunning = await transport.ConsumeAsync(subscription, overrun.Accept, Cancellation);
        var message = Message();
        await PublishAsync(transport, queue, message);
        await overrun.NextAsync();
        var other = new Inbox();

        // Act
        await using (await transport.ConsumeAsync(Reading(queue), other.Accept, Cancellation))
        {
            // Assert
            var redelivery = await other.NextAsync();
            Text(redelivery.Message).Should().Be(Text(message));
            redelivery.DeliveryCount.Should().Be(1);
            foreach (var next in new[] { Message() with { Id = "second" }, Message() with { Id = "third" } })
            {
                await PublishAsync(transport, queue, next);
                AssertFirstDelivery(await other.NextAsync(), next);
            }
        }
        release.SetResult();
        var last = Message() with { Id = "last" };
        await PublishAsync(transport, queue, last);
        AssertFirstDelivery(await overrun.NextAsync(), last);
    }

    [Fact]
    public async Task Dispose_HandlerStillEnding_WaitsForItsAnswerAndTakesNothingNew()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("ending");
        await transport.CreateQueueAsync(queue, Cancellation);
        var held = new TaskCompletionSource();
        var ending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource();
        var consumer = await transport.ConsumeAsync(Reading(queue), async (_, stopping) =>
        {
            await using var stopped = stopping.Register(ending.SetResult);
            held.SetResult();
            await release.Task;
            return Outcome.Done;
        }, Cancellation);
        await PublishAsync(transport, queue, Message());
        await held.Task.WaitAsync(_patience, Cancellation);
        var next = Message() with { Id = "next" };

        // Act
        var disposing = consumer.DisposeAsync().AsTask();
        await ending.Task.WaitAsync(_patience, Cancellation);
        await PublishAsync(transport, queue, next);
        var returnedEarly = disposing.IsCompleted;
        release.SetResult();
        await disposing.WaitAsync(_patience, Cancellation);

        // Assert
        returnedEarly.Should().BeFalse();
        var remaining = new Inbox();
        await using var replacement = await transport.ConsumeAsync(Reading(queue), remaining.Accept, Cancellation);
        AssertFirstDelivery(await remaining.NextAsync(), next);
        await remaining.AssertQuietAsync();
    }

    [Fact]
    public async Task Dispose_HandlerIgnoresItsToken_ReturnsAtItsDeadlineAndReturnsTheMessage()
    {
        // Arrange
        await using var transport = Open();
        var queue = Queue("stuck");
        await transport.CreateQueueAsync(queue, Cancellation);
        var release = new TaskCompletionSource();
        var stuck = new Inbox(release.Task);
        var subscription = new Subscription(queue.Name, 1, TimeSpan.FromSeconds(1));
        var consumer = await transport.ConsumeAsync(subscription, stuck.Accept, Cancellation);
        var message = Message();
        var start = Stopwatch.StartNew();
        await PublishAsync(transport, queue, message);
        await stuck.NextAsync();

        // Act
        await consumer.DisposeAsync().AsTask().WaitAsync(_patience, Cancellation);

        // Assert
        start.Elapsed.Should().BeGreaterThan(subscription.HandlerDeadline * 0.9, "a timer can fire slightly early");
        Text((await ReceiveAsync(transport, queue)).Message).Should().Be(Text(message));
        (await transport.CountAsync(queue.Name, Cancellation)).Should().Be(0);
        release.SetResult();
    }
}
