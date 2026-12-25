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
        await fixture.ControlAsync("stop_app");
        handler.Release.SetResult();
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("ReceivingInterrupted")));
        await fixture.ControlAsync("start_app");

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
        await fixture.ControlAsync("stop_app");
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("ReceivingInterrupted")));

        // Act
        var dispose = async () => await consumer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), Cancellation);

        // Assert
        await dispose.Should().NotThrowAsync();
        await fixture.ControlAsync("start_app");
    }

    [Fact]
    public async Task Redrive_QueueDoesNotConfirm_StopsWaitingAndKeepsTheDeadLetter()
    {
        // Arrange
        await using var transport = fixture.Open();
        var queue = await transport.DeclareAsync();
        await transport.PublishToQueueAsync($"{queue}.dlq", new(), TestMessages.Body("1"));
        // A broker short of memory stops reading from whoever publishes.
        await fixture.ControlAsync("set_vm_memory_high_watermark", "absolute", "1MB");

        // Act
        var redrive = () => transport.RedriveAsync(queue, Cancellation).WaitAsync(TimeSpan.FromMinutes(1), Cancellation);

        // Assert
        await redrive.Should().ThrowAsync<TimeoutException>().WithMessage($"The queue '{queue}' did not confirm*");
        await fixture.ControlAsync("set_vm_memory_high_watermark", "0.6");
        await TestMessages.UntilAsync(async () => await transport.CountAsync(queue, Cancellation) == 1);
    }
}
