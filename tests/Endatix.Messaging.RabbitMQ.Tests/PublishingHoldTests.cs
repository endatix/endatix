using Microsoft.Extensions.Time.Testing;

namespace Endatix.Messaging.RabbitMQ.Tests;

public sealed class PublishingHoldTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider _time = new();

    [Fact]
    public async Task GiveUpAfterAsync_NoHold_CompletesAtTheTimeout()
    {
        // Arrange
        var hold = new PublishingHold(_time);
        var giveUp = hold.GiveUpAfterAsync(hold.Now(), _timeout, TestContext.Current.CancellationToken);

        // Act
        var early = await AdvanceAsync(_timeout - TimeSpan.FromMilliseconds(1), giveUp);
        var due = await AdvanceAsync(TimeSpan.FromMilliseconds(1), giveUp);

        // Assert
        (early, due).Should().Be((false, true));
    }

    [Fact]
    public async Task GiveUpAfterAsync_BlockedPastTheTimeout_WaitsAFullTimeoutAfterTheUnblock()
    {
        // Arrange
        var hold = new PublishingHold(_time);
        var giveUp = hold.GiveUpAfterAsync(hold.Now(), _timeout, TestContext.Current.CancellationToken);
        await AdvanceAsync(TimeSpan.FromSeconds(1), giveUp);
        hold.Block();
        var whileBlocked = await AdvanceAsync(5 * _timeout, giveUp);

        // Act
        hold.Unblock();
        var justAfter = await AdvanceAsync(_timeout - TimeSpan.FromMilliseconds(1), giveUp);
        var due = await AdvanceAsync(TimeSpan.FromMilliseconds(1), giveUp);

        // Assert
        (whileBlocked, justAfter, due).Should().Be((false, false, true));
    }

    [Fact]
    public async Task GiveUpAfterAsync_BlockStartsAndEndsWithinTheTimeout_CountsFromTheUnblock()
    {
        // Arrange
        var hold = new PublishingHold(_time);
        var giveUp = hold.GiveUpAfterAsync(hold.Now(), _timeout, TestContext.Current.CancellationToken);
        await AdvanceAsync(TimeSpan.FromSeconds(2), giveUp);
        hold.Block();
        await AdvanceAsync(TimeSpan.FromSeconds(3), giveUp);
        hold.Unblock();

        // Act
        var atTheFirstDeadline = await AdvanceAsync(TimeSpan.FromSeconds(5), giveUp);
        var due = await AdvanceAsync(TimeSpan.FromSeconds(5), giveUp);

        // Assert
        (atTheFirstDeadline, due).Should().Be((false, true));
    }

    [Fact]
    public async Task GiveUpAfterAsync_ConnectionLostAndRecovered_CountsFromTheRecovery()
    {
        // Arrange
        var hold = new PublishingHold(_time);
        var giveUp = hold.GiveUpAfterAsync(hold.Now(), _timeout, TestContext.Current.CancellationToken);
        hold.Lose();
        await AdvanceAsync(2 * _timeout, giveUp);

        // Act
        hold.Recover();
        var justAfter = await AdvanceAsync(_timeout - TimeSpan.FromMilliseconds(1), giveUp);
        var due = await AdvanceAsync(TimeSpan.FromMilliseconds(1), giveUp);

        // Assert
        (justAfter, due).Should().Be((false, true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(10_000)]
    public async Task GiveUpAfterAsync_TimeoutAlreadySpent_CompletesAtOnce(int millisecondsPast)
    {
        // Arrange
        var hold = new PublishingHold(_time);
        var sent = hold.Now();
        _time.Advance(_timeout + TimeSpan.FromMilliseconds(millisecondsPast));

        // Act
        var giveUp = hold.GiveUpAfterAsync(sent, _timeout, TestContext.Current.CancellationToken);

        // Assert
        await giveUp.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        giveUp.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task GiveUpAfterAsync_StoppedWhileBlocked_IsCanceled()
    {
        // Arrange
        var hold = new PublishingHold(_time);
        using var stop = new CancellationTokenSource();
        hold.Block();
        var giveUp = hold.GiveUpAfterAsync(hold.Now(), _timeout, stop.Token);

        // Act
        await stop.CancelAsync();

        // Assert
        await giveUp.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public void IsHeld_UnblockedWhileTheConnectionIsLost_StaysHeldUntilRecovery()
    {
        // Arrange
        var hold = new PublishingHold(_time);
        hold.Block();
        hold.Lose();

        // Act
        hold.Unblock();
        var afterUnblock = hold.IsHeld;
        hold.Recover();

        // Assert
        (afterUnblock, hold.IsHeld).Should().Be((true, false));
    }

    [Fact]
    public void IsHeld_RecoveredWhileBlocked_IsReleasedOnTheNewConnection()
    {
        // Arrange
        var hold = new PublishingHold(_time);
        hold.Block();
        hold.Lose();

        // Act
        hold.Recover();

        // Assert
        hold.IsHeld.Should().BeFalse();
    }

    [Fact]
    public async Task ReleasedAsync_HeldPastTheTimeout_ThrowsTimeoutException()
    {
        // Arrange
        var hold = new PublishingHold(_time);
        hold.Block();
        var released = hold.ReleasedAsync(_timeout, TestContext.Current.CancellationToken);

        // Act
        var early = await AdvanceAsync(_timeout - TimeSpan.FromMilliseconds(1), released);
        await AdvanceAsync(TimeSpan.FromMilliseconds(1), released);

        // Assert
        early.Should().BeFalse();
        await released.Invoking(task => task).Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task ReleasedAsync_UnblockedWithinTheTimeout_Completes()
    {
        // Arrange
        var hold = new PublishingHold(_time);
        hold.Block();
        var released = hold.ReleasedAsync(_timeout, TestContext.Current.CancellationToken);
        await AdvanceAsync(_timeout / 2, released);

        // Act
        hold.Unblock();

        // Assert
        await released.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        released.IsCompletedSuccessfully.Should().BeTrue();
    }

    // Advances the fake clock, then lets the waiting task run its continuation before reporting whether it completed.
    private async Task<bool> AdvanceAsync(TimeSpan by, Task waiting)
    {
        _time.Advance(by);
        await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken));
        return waiting.IsCompleted;
    }
}
