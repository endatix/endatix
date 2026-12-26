using System.Diagnostics;

namespace Endatix.Messaging.RabbitMQ.Tests;

/// <summary>Publishing while RabbitMQ blocks, drops, freezes or closes a channel. These disturb the broker, so they have one of their own.</summary>
public sealed class PublishingFaultTests(RabbitMqFixture fixture) : IClassFixture<RabbitMqFixture>
{
    private static readonly TimeSpan _confirmTimeout = TimeSpan.FromSeconds(2);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PublishAsync_BrokerBlocksPastTheConfirmTimeout_CompletesAfterTheUnblockWithOneCopy()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var transport = Open(logs);
        var queue = await transport.DeclareAsync();
        await using var blocked = await fixture.BlockPublishersAsync();
        // RabbitMQ blocks a connection when it next publishes, so this one is in flight when the block starts.
        var publish = transport.PublishAsync(queue, TestMessages.Message("1"), Cancellation);
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingBlocked")));
        await Task.Delay(2 * _confirmTimeout, Cancellation);
        var completedWhileBlocked = publish.IsCompleted;

        // Act
        await blocked.DisposeAsync();
        await publish.WaitAsync(TestMessages.Patience, Cancellation);

        // Assert
        completedWhileBlocked.Should().BeFalse();
        (await transport.WaitingAsync(queue)).Should().Be(1);
    }

    [Fact]
    public async Task PublishAsync_StartedWhileBlocked_SendsNothingAndFailsAfterTheConfirmTimeout()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var transport = Open(logs);
        var queue = await transport.DeclareAsync();
        Task first;
        await using (await fixture.BlockPublishersAsync())
        {
            first = transport.PublishAsync(queue, TestMessages.Message("1"), Cancellation);
            await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingBlocked")));

            // Act
            var second = () => transport.PublishAsync(queue, TestMessages.Message("2"), Cancellation);

            // Assert
            await second.Should().ThrowAsync<MessageNotConfirmedException>().WithMessage("*RabbitMQ blocked publishing*so nothing was sent.");
        }
        await first.WaitAsync(TestMessages.Patience, Cancellation);
        await Task.Delay(TimeSpan.FromMilliseconds(500), Cancellation);
        (await transport.WaitingAsync(queue)).Should().Be(1);
        (await transport.TakeAsync(queue)).BasicProperties.MessageId.Should().Be("1");
    }

    [Fact]
    public async Task PublishAsync_ConnectionDropped_WaitsForTheRecoveryAndSucceeds()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var transport = Open(logs, TimeSpan.FromSeconds(10));
        var queue = await transport.DeclareAsync();
        await transport.PublishIdsAsync(queue, "1");
        await fixture.ControlAsync("close_all_user_connections", "worker", "test");
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingConnectionLost")));

        // Act
        await transport.PublishIdsAsync(queue, "2");

        // Assert
        logs.Contain("PublishingConnectionRecovered").Should().BeTrue();
        (await transport.WaitingAsync(queue)).Should().Be(2);
    }

    [Fact]
    public async Task PublishAsync_BrokerClosesTheChannelOverAnOversizedMessage_FailsThatOneAndSendsTheNextOnANewChannel()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var transport = Open(logs);
        var queue = await transport.DeclareAsync();
        var oversized = TestMessages.Message("1") with { Data = System.Text.Json.JsonSerializer.SerializeToElement(new string('x', RabbitMqFixture.MAX_MESSAGE_SIZE)) };
        var publish = () => transport.PublishAsync(queue, oversized, Cancellation);
        await publish.Should().ThrowAsync<MessageNotConfirmedException>().WithMessage("*the channel or the connection closed*");

        // Act
        await transport.PublishIdsAsync(queue, "2");

        // Assert
        logs.Contain("PublishingConnectionLost").Should().BeFalse();
        (await transport.TakeAsync(queue)).BasicProperties.MessageId.Should().Be("2");
    }

    [Theory]
    [InlineData(false, "no channel opened within")]
    [InlineData(true, "no confirmation came within")]
    public async Task PublishAsync_BrokerStopsAnswering_FailsWithinTheConfirmTimeout(bool channelOpen, string problem)
    {
        // Arrange
        await using var transport = Open();
        var queue = await transport.DeclareAsync();
        if (channelOpen)
        {
            await transport.PublishIdsAsync(queue, "1");
        }
        var started = Stopwatch.GetTimestamp();

        // Act
        Func<Task> publish;
        await using (await fixture.FreezeAsync())
        {
            publish = () => transport.PublishAsync(queue, TestMessages.Message("2"), Cancellation);
            await publish.Should().ThrowAsync<MessageNotConfirmedException>().WithMessage($"*{problem}*");
        }

        // Assert
        Stopwatch.GetElapsedTime(started).Should().BeLessThan(_confirmTimeout + TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Dispose_BrokerBlocksAPublishInFlight_EndsWithinTheCloseTimeout()
    {
        // Arrange
        var logs = new CapturedLogs();
        var transport = Open(logs, TimeSpan.FromMinutes(5));
        var queue = await transport.DeclareAsync();
        await transport.PublishIdsAsync(queue, "1");
        await using var blocked = await fixture.BlockPublishersAsync();
        var inFlight = transport.PublishAsync(queue, TestMessages.Message("2"), CancellationToken.None);
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingBlocked")));
        var started = Stopwatch.GetTimestamp();

        // Act
        await transport.DisposeAsync();

        // Assert
        Stopwatch.GetElapsedTime(started).Should().BeLessThan(2 * PublishingConnection.CloseTimeout);
        await inFlight.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    [Fact]
    public async Task Dispose_BrokerFrozen_EndsWithinTheCloseTimeout()
    {
        // Arrange
        var transport = Open();
        var queue = await transport.DeclareAsync();
        await transport.PublishIdsAsync(queue, "1");
        await using var frozen = await fixture.FreezeAsync();
        var started = Stopwatch.GetTimestamp();

        // Act
        await transport.DisposeAsync();

        // Assert
        Stopwatch.GetElapsedTime(started).Should().BeLessThan(2 * PublishingConnection.CloseTimeout);
    }

    private RabbitMqTestTransport Open(CapturedLogs? logs = null, TimeSpan? confirmTimeout = null)
    {
        var settings = fixture.Settings;
        settings[$"{RabbitMqOptions.SECTION_NAME}:{nameof(RabbitMqOptions.ConfirmTimeout)}"] = (confirmTimeout ?? _confirmTimeout).ToString();
        return fixture.Open(logs, settings);
    }
}
