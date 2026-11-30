using System.Diagnostics;

namespace Endatix.Messaging.Tests;

public abstract partial class TransportContractTests
{
    protected abstract bool IsDurable { get; }

    /// <summary>The durable adapter supplies a child command that consumes from queue, writes
    /// "HOLDING {MessageId}" on stdout inside its handler, flushes and waits without acknowledging.</summary>
    protected abstract ProcessStartInfo HoldingConsumer(string queue);

    [Fact]
    public async Task Consume_SubscriberStartsLate_ReceivesPreviouslyPublishedMessage()
    {
        // Arrange
        Assert.SkipUnless(IsDurable, "Requires a durable queue shared by independent transport instances.");
        await using var publisher = Open();
        var subscription = Subscriber("late");
        var message = Message();
        await publisher.DeclareAsync([subscription], Cancellation);
        await publisher.PublishAsync(message, Cancellation);

        // Act
        await using var worker = Open();
        var received = await ReceiveAsync(worker, subscription);

        // Assert
        received.Should().BeEquivalentTo(message);
    }

    [Fact]
    public async Task Publish_TransportRestarts_ConfirmedMessageSurvives()
    {
        // Arrange
        Assert.SkipUnless(IsDurable, "Requires confirmed messages to outlive their publishing instance.");
        var subscription = Subscriber("restart");
        var message = Message();
        await using (var publisher = Open())
        {
            await publisher.DeclareAsync([subscription], Cancellation);
            await publisher.PublishAsync(message, Cancellation);
        }

        // Act
        await using var restarted = Open();
        await restarted.DeclareAsync([subscription], Cancellation);
        var received = await ReceiveAsync(restarted, subscription);

        // Assert
        received.Should().BeEquivalentTo(message);
    }

    [Fact]
    public async Task Consume_ProcessKilledWithDeliveryInFlight_RedeliversTheMessage()
    {
        // Arrange
        Assert.SkipUnless(IsDurable, "Requires recovery of an unacknowledged delivery after the consumer process dies.");
        await using var publisher = Open();
        var subscription = Subscriber("crash");
        await publisher.DeclareAsync([subscription], Cancellation);
        var message = Message();
        await publisher.PublishAsync(message, Cancellation);

        // Act
        await KillWhileHoldingAsync(subscription.Queue, message.MessageId);
        await using var replacement = Open();
        var received = await ReceiveAsync(replacement, subscription);

        // Assert
        received.Should().BeEquivalentTo(message, options => options.Excluding(e => e.DeliveryCount));
        received.DeliveryCount.Should().BeGreaterThan(0);
    }

    private static async Task<Envelope> ReceiveAsync(IMessageTransport transport, Subscription subscription)
    {
        var inbox = new Inbox();
        await using var consumer = await transport.ConsumeAsync(new(subscription.Queue, 1), inbox.Accept, Cancellation);
        return await inbox.NextAsync();
    }

    private async Task KillWhileHoldingAsync(string queue, string id)
    {
        var forcedExitCode = OperatingSystem.IsWindows() ? -1 : 128 + 9; // TerminateProcess or SIGKILL.
        var start = HoldingConsumer(queue);
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Consumer did not start.");
        try
        {
            await WaitForHoldingAsync(process.StandardOutput, id);
            Assert.False(process.HasExited, "Consumer exited after reporting its delivery.");
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(Cancellation);
            Assert.Equal(forcedExitCode, process.ExitCode);
        }
        catch
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
            await process.WaitForExitAsync(Cancellation);
            throw;
        }
    }

    private static async Task WaitForHoldingAsync(StreamReader output, string id)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        while (await output.ReadLineAsync(deadline.Token) is { } line)
        {
            if (line == $"HOLDING {id}")
            {
                return;
            }
        }
        Assert.Fail("Consumer exited before holding the expected message.");
    }
}
