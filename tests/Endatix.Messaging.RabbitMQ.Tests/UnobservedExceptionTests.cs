using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;

namespace Endatix.Messaging.RabbitMQ.Tests;

/// <summary>A task nobody waits for any more can still fail, which a host may treat as a fault of its own.</summary>
public sealed class UnobservedExceptionTests
{
    private static readonly QueuedMessage _message = new(1, 0, TestMessages.Body("1"));

    public static TheoryData<string, Func<Task>> LateFailures => new()
    {
        { "a callback on the handler's token", CancelledCallbackThrowsAsync },
        { "a handler that outlives the stop", HandlerThrowsAfterTheStopAsync },
        { "a cancel the broker answers too late", CancelFailsAfterTheStopAsync }
    };

    [Theory]
    [MemberData(nameof(LateFailures), DisableDiscoveryEnumeration = true)]
    public async Task Stop_SomethingFailsAfterwards_LeavesNoUnobservedException(string source, Func<Task> failLate)
    {
        // Arrange
        var unobserved = 0;
        // Other tests run beside this one, so only this test's own exception counts.
        void Count(object? sender, UnobservedTaskExceptionEventArgs args) =>
            unobserved += args.Exception.Flatten().InnerExceptions.OfType<LateException>().Count();
        TaskScheduler.UnobservedTaskException += Count;

        try
        {
            // Act
            await failLate();
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            // Assert
            unobserved.Should().Be(0, $"{source} must not surface as an unobserved exception");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Count;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task CancelledCallbackThrowsAsync()
    {
        var caller = Caller(TimeSpan.FromMilliseconds(50), async (_, cancellationToken) =>
        {
            await using var callback = cancellationToken.Register(() => throw new LateException());
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return Outcome.Done;
        });
        var answer = await caller.CallAsync(_message, CancellationToken.None);
        await answer.Handler;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task HandlerThrowsAfterTheStopAsync()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = Caller(TimeSpan.FromMilliseconds(50), async (_, _) =>
        {
            await release.Task;
            throw new LateException();
        });
        await caller.CallAsync(_message, CancellationToken.None);
        release.SetResult();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task CancelFailsAfterTheStopAsync()
    {
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = Substitute.For<IChannel>();
        channel.IsOpen.Returns(true);
        channel.BasicCancelAsync("", false, CancellationToken.None).ReturnsForAnyArgs(async _ => await answered.Task);
        var reader = await QueueReader.OpenAsync(channel, new("queue", 1, TestMessages.Patience), CancellationToken.None);
        await reader.StopAsync();
        answered.SetException(new LateException());
        await answered.Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private static HandlerCaller Caller(TimeSpan deadline, Func<Delivery, CancellationToken, Task<Outcome>> handler) =>
        new(new("queue", 1, deadline), handler, NullLogger.Instance);

    private sealed class LateException() : Exception("Too late.");
}
