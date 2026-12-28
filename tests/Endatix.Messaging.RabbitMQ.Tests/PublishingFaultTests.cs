using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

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
        await using var blocked = await fixture.BlockPublishersAsync();
        var first = transport.PublishAsync(queue, TestMessages.Message("1"), Cancellation);
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingBlocked")));

        // Act
        var second = await Record(transport.PublishAsync(queue, TestMessages.Message("2"), Cancellation));
        await blocked.DisposeAsync();
        await first.WaitAsync(TestMessages.Patience, Cancellation);

        // Assert
        second.Should().BeOfType<MessageNotConfirmedException>().Which.Message.Should().Match("*RabbitMQ blocked publishing*so nothing was sent.");
        await Task.Delay(TimeSpan.FromMilliseconds(500), Cancellation);
        (await transport.WaitingAsync(queue)).Should().Be(1);
    }

    [Fact]
    public async Task CanPublish_BrokerBlocksThenUnblocks_IsFalseOnlyWhileBlocked()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var transport = Open(logs, TestMessages.Patience);
        var queue = await transport.DeclareAsync();
        await using var blocked = await fixture.BlockPublishersAsync();
        var publish = transport.PublishAsync(queue, TestMessages.Message("1"), Cancellation);
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingBlocked")));
        var whileBlocked = transport.CanPublish;

        // Act
        await blocked.DisposeAsync();
        await publish.WaitAsync(TestMessages.Patience, Cancellation);

        // Assert
        (whileBlocked, transport.CanPublish).Should().Be((false, true));
    }

    [Fact]
    public async Task CanPublish_ConnectionLostThenRecovered_IsFalseUntilTheRecovery()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var transport = Open(logs);
        var queue = await transport.DeclareAsync();
        await transport.PublishIdsAsync(queue, "1");
        await using var stopped = await fixture.StopAppAsync();
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingConnectionLost")));
        var whileLost = transport.CanPublish;

        // Act
        await stopped.DisposeAsync();
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingConnectionRecovered")));

        // Assert
        (whileLost, transport.CanPublish).Should().Be((false, true));
    }

    [Fact]
    public async Task CanPublish_BrokerNeverReachable_StaysFalseAndAPublishSendsNothing()
    {
        // Arrange
        var logs = new CapturedLogs();
        var settings = fixture.Settings;
        settings[$"{RabbitMqOptions.SECTION_NAME}:{nameof(RabbitMqOptions.ConnectionString)}"] = "amqp://user:password@127.0.0.1:1/";
        await using var transport = Open(logs, settings: settings);
        var before = transport.CanPublish;
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingConnectionFailed")));

        // Act
        var failure = await Record(transport.PublishAsync("orders", TestMessages.Message("1"), Cancellation));

        // Assert
        (before, transport.CanPublish).Should().Be((false, false));
        failure.Should().BeOfType<MessageNotConfirmedException>().Which.Message.Should().Contain("the connection did not open");
        // The publish waited the confirm timeout of 2 s, while the open was retried every second.
        logs.Count("PublishingConnectionFailed").Should().Be(1);
    }

    [Fact]
    public async Task PublishAsync_WrongPassword_NamesTheRefusal()
    {
        // Arrange
        var logs = new CapturedLogs();
        var settings = fixture.Settings;
        settings[$"{RabbitMqOptions.SECTION_NAME}:{nameof(RabbitMqOptions.ConnectionString)}"] = fixture.ConnectionString(RabbitMqFixture.WORKER, "wrong");
        await using var transport = Open(logs, settings: settings);

        // Act
        var failure = await Record(transport.PublishAsync("orders", TestMessages.Message("1"), Cancellation));

        // Assert
        failure.Should().BeOfType<MessageNotConfirmedException>().Which.Message.Should().Contain("ACCESS_REFUSED");
        failure!.InnerException.Should().BeOfType<BrokerUnreachableException>();
        logs.Text.Should().Contain("ACCESS_REFUSED");
    }

    [Fact]
    public async Task Dispose_WhileTheOpenIsRetried_StopsTrying()
    {
        // Arrange
        await using var listener = new ClosingListener();
        var transport = OpenAt(listener);
        _ = transport.CanPublish;
        await TestMessages.UntilAsync(() => Task.FromResult(listener.Accepted >= 2));

        // Act
        await transport.DisposeAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(500), Cancellation);
        var afterDispose = listener.Accepted;
        await Task.Delay(TimeSpan.FromSeconds(3), Cancellation);

        // Assert
        listener.Accepted.Should().Be(afterDispose);
    }

    [Fact]
    public async Task CanPublish_AfterDispose_OpensNothing()
    {
        // Arrange
        await using var listener = new ClosingListener();
        var transport = OpenAt(listener);
        await transport.DisposeAsync();

        // Act
        var canPublish = transport.CanPublish;
        await Task.Delay(TimeSpan.FromSeconds(2), Cancellation);

        // Assert
        (canPublish, listener.Accepted).Should().Be((false, 0));
    }

    [Fact]
    public async Task Dispose_Twice_DoesNotThrow()
    {
        // Arrange
        await using var transport = Open();
        var queue = await transport.DeclareAsync();
        await transport.PublishIdsAsync(queue, "1");
        var connection = transport.Product.GetRequiredService<PublishingConnection>();
        await connection.DisposeAsync();

        // Act
        var again = async () => await connection.DisposeAsync();

        // Assert
        await again.Should().NotThrowAsync();
    }

    [Fact]
    public async Task CanPublish_BrokerStartsAfterTheHost_TurnsTrueWithoutAPublish()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var stopped = await fixture.StopAppAsync();
        await using var transport = Open(logs);
        var whileDown = transport.CanPublish;
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingConnectionFailed")));

        // Act
        await stopped.DisposeAsync();
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingConnectionRecovered")));

        // Assert
        (whileDown, transport.CanPublish).Should().Be((false, true));
    }

    [Fact]
    public async Task PublishAsync_MoreCallersThanChannelsWhileFrozen_GivesEveryChannelBackAfterward()
    {
        // Arrange
        await using var transport = Open();
        var queue = await transport.DeclareAsync();
        await transport.PublishIdsAsync(queue, "warm-up");
        var connection = transport.Product.GetRequiredService<PublishingConnection>();
        await using var frozen = await fixture.FreezeAsync();
        var ids = Enumerable.Range(1, PublishingConnection.MAX_CHANNELS + 6).Select(id => $"{id}");
        await Task.WhenAll(ids.Select(id => Record(transport.PublishAsync(queue, TestMessages.Message(id), Cancellation))));

        // Act
        await frozen.DisposeAsync();
        await transport.PublishIdsAsync(queue, "after");

        // Assert
        connection.FreeChannels.Should().Be(PublishingConnection.MAX_CHANNELS);
        await TestMessages.UntilAsync(async () => await fixture.CountChannelsAsync(RabbitMqFixture.WORKER) <= 1);
    }

    [Fact]
    public async Task PublishAsync_ConnectionLostAfterTheSend_ThrowsMessageNotConfirmedException()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var transport = Open(logs, TimeSpan.FromMinutes(1));
        var queue = await transport.DeclareAsync();
        await using var blocked = await fixture.BlockPublishersAsync();
        var sent = transport.PublishAsync(queue, TestMessages.Message("1"), Cancellation);
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingBlocked")));

        // Act
        await fixture.CloseConnectionsAsync(RabbitMqFixture.WORKER);

        // Assert
        (await Record(sent)).Should().BeOfType<MessageNotConfirmedException>()
            .Which.Message.Should().Contain("the channel or the connection closed");
    }

    [Fact]
    public async Task PublishAsync_WaitingForAChannelWhenABlockStarts_SendsNothingAndFailsWithinTheConfirmTimeout()
    {
        // Arrange
        var logs = new CapturedLogs();
        var confirmTimeout = TimeSpan.FromSeconds(5);
        await using var transport = Open(logs, confirmTimeout);
        var queue = await transport.DeclareAsync();
        await transport.PublishIdsAsync(queue, "warm-up");
        var connection = transport.Product.GetRequiredService<PublishingConnection>();
        var channels = new List<IChannel>();
        for (var rented = 0; rented < PublishingConnection.MAX_CHANNELS; rented++)
        {
            channels.Add(await connection.RentAsync(Cancellation));
        }
        var started = Stopwatch.GetTimestamp();
        var waiting = transport.PublishAsync(queue, TestMessages.Message("waiting"), Cancellation);
        await using var blocked = await fixture.BlockPublishersAsync();
        // RabbitMQ blocks a connection when it next publishes.
        var trigger = channels[0].BasicPublishAsync("", queue, mandatory: true, new BasicProperties(), new byte[] { 1 }, Cancellation).AsTask();
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingBlocked")));

        // Act
        connection.Return(channels[1]);
        var failure = await Record(waiting);

        // Assert
        Stopwatch.GetElapsedTime(started).Should().BeLessThan(confirmTimeout + TimeSpan.FromSeconds(2));
        failure.Should().BeOfType<MessageNotConfirmedException>().Which.Message.Should().Contain("blocked publishing");
        await blocked.DisposeAsync();
        await trigger.WaitAsync(TestMessages.Patience, Cancellation);
        (await transport.WaitingAsync(queue)).Should().Be(2);
    }

    [Fact]
    public async Task PublishAsync_CancelledWhileTheBrokerBlocksIt_ThrowsOperationCanceledException()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var transport = Open(logs, TimeSpan.FromMinutes(1));
        var queue = await transport.DeclareAsync();
        await using var blocked = await fixture.BlockPublishersAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var publish = transport.PublishAsync(queue, TestMessages.Message("1"), cancellation.Token);
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingBlocked")));

        // Act
        await cancellation.CancelAsync();

        // Assert
        (await Record(publish)).Should().BeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public async Task PublishAsync_ConnectionLostBeforeThePublish_WaitsForTheRecoveryAndSucceeds()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var transport = Open(logs, TestMessages.Patience);
        var queue = await transport.DeclareAsync();
        await transport.PublishIdsAsync(queue, "1");
        await using var stopped = await fixture.StopAppAsync();
        await TestMessages.UntilAsync(() => Task.FromResult(logs.Contain("PublishingConnectionLost")));
        var publish = transport.PublishAsync(queue, TestMessages.Message("2"), Cancellation);

        // Act
        await stopped.DisposeAsync();
        await publish.WaitAsync(TestMessages.Patience, Cancellation);

        // Assert
        (await transport.WaitingAsync(queue)).Should().Be(2);
    }

    [Fact]
    public async Task PublishAsync_BrokerClosesTheChannelOverAnOversizedMessage_SendsTheNextOnANewChannel()
    {
        // Arrange
        var logs = new CapturedLogs();
        await using var transport = Open(logs);
        var queue = await transport.DeclareAsync();
        var oversized = TestMessages.Message("1") with { Data = JsonSerializer.SerializeToElement(new string('x', RabbitMqFixture.MAX_MESSAGE_SIZE)) };
        var refused = await Record(transport.PublishAsync(queue, oversized, Cancellation));

        // Act
        await transport.PublishIdsAsync(queue, "2");

        // Assert
        refused.Should().BeOfType<MessageNotConfirmedException>().Which.Message.Should().Contain("the channel or the connection closed");
        logs.Contain("PublishingConnectionLost").Should().BeFalse();
        (await transport.TakeAsync(queue)).BasicProperties.MessageId.Should().Be("2");
    }

    [Theory]
    [InlineData(false, "no channel to publish on")]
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
        else
        {
            await TestMessages.UntilAsync(() => Task.FromResult(transport.CanPublish));
        }
        await using var frozen = await fixture.FreezeAsync();
        var started = Stopwatch.GetTimestamp();

        // Act
        var failure = await Record(transport.PublishAsync(queue, TestMessages.Message("2"), Cancellation));

        // Assert
        Stopwatch.GetElapsedTime(started).Should().BeLessThan(_confirmTimeout + TimeSpan.FromSeconds(3));
        failure.Should().BeOfType<MessageNotConfirmedException>().Which.Message.Should().Contain(problem);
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
        (await Record(inFlight)).Should().BeOfType<MessageNotConfirmedException>();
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

    [Fact]
    public async Task Dispose_HealthyBroker_LogsNoLostConnection()
    {
        // Arrange
        var logs = new CapturedLogs();
        var transport = Open(logs);
        var queue = await transport.DeclareAsync();
        await transport.PublishIdsAsync(queue, "1");

        // Act
        await transport.DisposeAsync();

        // Assert
        logs.Contain("PublishingConnectionLost").Should().BeFalse();
    }

    private static async Task<Exception?> Record(Task publish)
    {
        try
        {
            await publish.WaitAsync(TestMessages.Patience, Cancellation);
            return null;
        }
        catch (Exception exception) when (exception is not TimeoutException)
        {
            return exception;
        }
    }

    private RabbitMqTestTransport OpenAt(ClosingListener listener)
    {
        var settings = fixture.Settings;
        settings[$"{RabbitMqOptions.SECTION_NAME}:{nameof(RabbitMqOptions.ConnectionString)}"] = listener.ConnectionString;
        return Open(settings: settings);
    }

    private RabbitMqTestTransport Open(CapturedLogs? logs = null, TimeSpan? confirmTimeout = null,
        Dictionary<string, string?>? settings = null)
    {
        settings ??= fixture.Settings;
        settings[$"{RabbitMqOptions.SECTION_NAME}:{nameof(RabbitMqOptions.ConfirmTimeout)}"] = (confirmTimeout ?? _confirmTimeout).ToString();
        return fixture.Open(logs, settings);
    }
}
