using System.Diagnostics;

namespace Endatix.Messaging.Tests;

public abstract partial class TransportContractTests
{
    protected abstract bool IsDurable { get; }

    /// <summary>
    /// A durable transport supplies a child command that consumes from the queue, writes "HOLDING {message id}" to
    /// stdout inside its handler, flushes, and waits without answering.
    /// </summary>
    protected abstract ProcessStartInfo HoldingConsumer(string queue);

    [Fact]
    public async Task Consume_SubscriberStartsLate_ReceivesPreviouslyPublishedMessage()
    {
        // Arrange
        Assert.SkipUnless(IsDurable, "Requires a durable queue shared by independent transport instances.");
        await using var publisher = Open();
        var queue = Queue("late");
        var message = Message();
        await publisher.EnsureAsync(queue, Cancellation);
        await PublishAsync(publisher, queue, message);

        // Act
        await using var worker = Open();
        var received = await ReceiveAsync(worker, queue);

        // Assert
        AssertFirstDelivery(received, message);
    }

    [Fact]
    public async Task Publish_TransportRestarts_ConfirmedMessageSurvives()
    {
        // Arrange
        Assert.SkipUnless(IsDurable, "Requires confirmed messages to outlive their publishing instance.");
        var queue = Queue("restart");
        var message = Message();
        await using (var publisher = Open())
        {
            await publisher.EnsureAsync(queue, Cancellation);
            await PublishAsync(publisher, queue, message);
        }

        // Act
        await using var restarted = Open();
        await restarted.EnsureAsync(queue, Cancellation);
        var received = await ReceiveAsync(restarted, queue);

        // Assert
        AssertFirstDelivery(received, message);
    }

    [Fact]
    public async Task Consume_ProcessKilledWithDeliveryInFlight_RedeliversTheMessage()
    {
        // Arrange
        Assert.SkipUnless(IsDurable, "Requires recovery of an unanswered delivery after the consumer process dies.");
        await using var publisher = Open();
        var queue = Queue("crash");
        await publisher.EnsureAsync(queue, Cancellation);
        var message = Message();
        await PublishAsync(publisher, queue, message);

        // Act
        await KillWhileHoldingAsync(queue.Name, message.Id);
        await using var replacement = Open();
        var received = await ReceiveAsync(replacement, queue);

        // Assert
        Text(received.Message).Should().Be(Text(message));
        received.DeliveryCount.Should().BeGreaterThan(0);
    }

    private async Task KillWhileHoldingAsync(string queue, string id)
    {
        var forcedExitCode = OperatingSystem.IsWindows() ? -1 : 128 + 9; // TerminateProcess or SIGKILL.
        var start = HoldingConsumer(queue);
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The consumer did not start.");
        try
        {
            await WaitForHoldingAsync(process.StandardOutput, id);
            process.HasExited.Should().BeFalse("the consumer must still hold its delivery");
        }
        finally
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(Cancellation);
        }
        process.ExitCode.Should().Be(forcedExitCode);
    }

    private static async Task WaitForHoldingAsync(StreamReader output, string id)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        deadline.CancelAfter(_patience);
        while (await output.ReadLineAsync(deadline.Token) is { } line)
        {
            if (line == $"HOLDING {id}")
            {
                return;
            }
        }
        Assert.Fail("The consumer exited before it held the expected message.");
    }
}
