using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Endatix.Messaging.RabbitMQ.Tests;

/// <summary>These stop or block the broker, so they have one of their own.</summary>
public sealed class RecoveryTests(RabbitMqFixture fixture) : IClassFixture<RabbitMqFixture>
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private static Subscription Reading(string queue, int freeSlots = 1) => new(queue, freeSlots, TimeSpan.FromMinutes(1));

    [Fact]
    public async Task Consume_BrokerRestartsWhileHandling_RedeliversTheMessageAndGoesOn()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var worker = fixture.Open(logs);
        string queue;
        await using (var before = fixture.Open())
        {
            queue = await before.DeclareAsync(deliveryLimit: 10);
            await before.PublishIdsAsync(queue, "1", "2", "3");
        }
        var handler = new HeldHandler();
        await using var consumer = await worker.ConsumeAsync(Reading(queue, freeSlots: 2), handler.HandleAsync, Cancellation);
        var interrupted = await handler.NextAsync(2);

        // Act
        await using (await fixture.StopAppAsync())
        {
            handler.Release.SetResult();
            await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("ReceivingInterrupted")));
        }

        // Assert
        var after = await handler.NextAsync(3);
        interrupted.Select(delivery => delivery.Message.Id).Should().BeEquivalentTo("1", "2");
        after.Select(delivery => delivery.Message.Id).Should().BeEquivalentTo("1", "2", "3");
        await using var observer = fixture.Open();
        await observer.PublishIdsAsync(queue, "4");
        (await handler.NextAsync()).Message.Id.Should().Be("4");
        await consumer.DisposeAsync();
        (await observer.WaitingAsync(queue)).Should().Be(0);
        (await observer.CountAsync(queue, Cancellation)).Should().Be(0);
        logs.Text.Should().NotContain(RabbitMqFixture.WORKER_PASSWORD).And.NotContain(Uri.EscapeDataString(RabbitMqFixture.WORKER_PASSWORD));
    }

    [Fact]
    public async Task Dispose_BrokerIsDown_EndsWithoutWaitingForIt()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var worker = fixture.Open(logs);
        string queue;
        await using (var before = fixture.Open())
        {
            queue = await before.DeclareAsync();
        }
        var consumer = await worker.ConsumeAsync(Reading(queue), new HeldHandler().HandleAsync, Cancellation);
        await using var stopped = await fixture.StopAppAsync();
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("ReceivingInterrupted")));

        // Act
        var dispose = async () => await consumer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), Cancellation);

        // Assert
        await dispose.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Consume_ConnectionDropsAndComesBackAtOnce_WarnsOnce()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var worker = fixture.Open(logs);
        string queue;
        await using (var before = fixture.Open())
        {
            queue = await before.DeclareAsync(deliveryLimit: 10);
            await before.PublishIdsAsync(queue, "1", "2", "3");
        }
        var handler = new HeldHandler();
        await using var consumer = await worker.ConsumeAsync(Reading(queue, freeSlots: 3), handler.HandleAsync, Cancellation);
        await handler.NextAsync(3);

        // Act
        await fixture.ControlAsync("close_all_connections", "test");
        handler.Release.SetResult();
        var again = await handler.NextAsync(3);

        // Assert
        again.Should().OnlyContain(delivery => delivery.DeliveryCount == 1);
        logs.Count("ConnectionLost").Should().Be(1);
        logs.Contain("ReceivingInterrupted").Should().BeFalse();
        logs.Text.Should().NotContain(RabbitMqFixture.WORKER_PASSWORD).And.NotContain(Uri.EscapeDataString(RabbitMqFixture.WORKER_PASSWORD));
    }

    [Fact]
    public async Task Dispose_BrokerIsFrozenAndNoHandlerRuns_EndsWellWithinAHostShutdown()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        var host = fixture.CreateProduct();
        var consumer = await host.GetRequiredService<IMessageConsumer>()
            .ConsumeAsync(Reading(queue, freeSlots: 3), new HeldHandler().HandleAsync, Cancellation);
        await using var frozen = await fixture.FreezeAsync();

        // Act
        var stop = Stopwatch.StartNew();
        await consumer.DisposeAsync();
        var consumerStopped = stop.Elapsed;
        await host.DisposeAsync();
        var hostStopped = stop.Elapsed;

        // Assert
        consumerStopped.Should().BeLessThan(TimeSpan.FromSeconds(10));
        hostStopped.Should().BeLessThan(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Dispose_BrokerFreezesWhileSubscribingAgain_EndsWellWithinAHostShutdown()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var worker = fixture.Open(logs);
        var queue = await worker.DeclareAsync();
        var consumer = await worker.ConsumeAsync(Reading(queue, freeSlots: 3), new HeldHandler().HandleAsync, Cancellation);
        await (await worker.OwnerAsync()).QueueDeleteAsync(queue, cancellationToken: Cancellation);
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("ReceivingInterrupted")));
        await using var frozen = await fixture.FreezeAsync();
        // Longer than the pause between two tries, so each slot is in the middle of one.
        await Task.Delay(TimeSpan.FromSeconds(2), Cancellation);

        // Act
        var stop = Stopwatch.StartNew();
        await consumer.DisposeAsync();
        stop.Stop();

        // Assert
        stop.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Dispose_BrokerWakesUpBeforeTheHandlerAnswers_StillCountsTheAnswer()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        await transport.PublishIdsAsync(queue, "1");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = fixture.CreateProduct();
        var consumer = await host.GetRequiredService<IMessageConsumer>().ConsumeAsync(Reading(queue), async (_, _) =>
        {
            held.SetResult();
            await release.Task;
            return Outcome.Done;
        }, Cancellation);
        await held.Task.WaitAsync(TestMessages.Patience, Cancellation);
        await using var frozen = await fixture.FreezeAsync();

        // Act
        var stopping = consumer.DisposeAsync();
        await Task.Delay(QueueReader.StopPatience * 1.2, Cancellation); // The consumer has stopped waiting for the broker.
        await frozen.DisposeAsync();
        release.SetResult();
        await stopping;
        await host.DisposeAsync();

        // Assert
        await transport.PublishIdsAsync(queue, "2");
        var next = new HeldHandler();
        next.Release.SetResult();
        await using var replacement = await transport.ConsumeAsync(Reading(queue), next.HandleAsync, Cancellation);
        (await next.NextAsync()).Message.Id.Should().Be("2");
        await replacement.DisposeAsync();
        (await transport.WaitingAsync(queue)).Should().Be(0);
    }

    [Fact]
    public async Task Consume_HandlerRunsPastTheBrokersConsumerTimeout_IsNotGivenTheMessageAgain()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        await transport.PublishIdsAsync(queue, "1");
        var brokersTimeout = TimeSpan.FromSeconds(1);
        await using var shortTimeout = await fixture.LimitConsumerTimeoutAsync(brokersTimeout);
        var handler = new HeldHandler();
        await using var consumer = await transport.ConsumeAsync(Reading(queue), handler.HandleAsync, Cancellation);
        var first = await handler.NextAsync();

        // Act
        await Task.Delay(brokersTimeout * 3, Cancellation);
        handler.Release.SetResult();
        await transport.PublishIdsAsync(queue, "2");
        var next = await handler.NextAsync();

        // Assert
        first.Message.Id.Should().Be("1");
        next.Message.Id.Should().Be("2", "the broker must not have taken back the message while its handler ran");
    }

    [Fact]
    public async Task Redrive_QueueDisappearsAfterTheCheck_FailsAndKeepsTheDeadLetter()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        await transport.PublishToQueueAsync($"{queue}.dlq", new(), TestMessages.Body("1"));
        // Holds the publish back, so the queue can go between the check and the publish.
        await using var blocked = await fixture.BlockPublishersAsync();

        // Act
        var redrive = transport.RedriveAsync(queue, Cancellation);
        await TestMessages.UntilAsync(async () => await transport.WaitingAsync($"{queue}.dlq") == 0);
        await fixture.ControlAsync("delete_queue", queue);
        await blocked.DisposeAsync();

        // Assert
        await redrive.Awaiting(task => task).Should().ThrowAsync<PublishReturnException>();
        await TestMessages.UntilAsync(async () => await transport.CountAsync(queue, Cancellation) == 1);
    }

    [Fact]
    public async Task Redrive_BrokerBlocksPublishers_ConsumersGoOn()
    {
        // Arrange
        await using var transport = fixture.Open();
        var redriven = await transport.DeclareAsync();
        await transport.PublishToQueueAsync($"{redriven}.dlq", new(), TestMessages.Body("1"));
        var consumed = await transport.DeclareAsync();
        await transport.PublishIdsAsync(consumed, "1", "2", "3", "4");
        var handler = new HeldHandler();
        await using var consumer = await transport.ConsumeAsync(Reading(consumed), handler.HandleAsync, Cancellation);
        await handler.NextAsync();
        await using var blocked = await fixture.BlockPublishersAsync();

        // Act
        var redrive = () => transport.RedriveAsync(redriven, Cancellation);
        await redrive.Should().ThrowAsync<TimeoutException>();
        handler.Release.SetResult();
        var rest = await Record.ExceptionAsync(() => handler.NextAsync(3));

        // Assert
        await blocked.DisposeAsync();
        rest.Should().BeNull("a blocked redrive must not hold up the consumers");
        await TestMessages.UntilAsync(async () => await transport.CountAsync(redriven, Cancellation) == 1);
    }

    [Fact]
    public async Task Redrive_QueueDoesNotConfirm_StopsWaitingAndKeepsTheDeadLetter()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        await transport.PublishToQueueAsync($"{queue}.dlq", new(), TestMessages.Body("1"));
        await using var blocked = await fixture.BlockPublishersAsync();

        // Act
        var redrive = () => transport.RedriveAsync(queue, Cancellation).WaitAsync(TimeSpan.FromMinutes(1), Cancellation);

        // Assert
        await redrive.Should().ThrowAsync<TimeoutException>().WithMessage($"The queue '{queue}' did not confirm*");
        await blocked.DisposeAsync();
        await TestMessages.UntilAsync(async () => await transport.CountAsync(queue, Cancellation) == 1);
    }
}
