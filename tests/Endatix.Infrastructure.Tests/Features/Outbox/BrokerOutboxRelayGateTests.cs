using Endatix.Infrastructure.Features.Outbox;
using Endatix.Messaging;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.Infrastructure.Tests.Features.Outbox;

public sealed class BrokerOutboxRelayGateTests
{
    private readonly IOutboxRelayGate _relaySwitch = Substitute.For<IOutboxRelayGate>();
    private readonly IMessagePublisher _publisher = Substitute.For<IMessagePublisher>();

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task IsRelayEnabledAsync_RelaySwitchOn_IsOpenOnlyWhileTheBrokerCanPublish(bool canPublish, bool expected)
    {
        // Arrange
        _relaySwitch.IsRelayEnabledAsync(Arg.Any<CancellationToken>()).Returns(true);
        _publisher.CanPublish.Returns(canPublish);

        // Act
        var enabled = await Gate().IsRelayEnabledAsync(TestContext.Current.CancellationToken);

        // Assert
        enabled.Should().Be(expected);
    }

    [Fact]
    public async Task IsRelayEnabledAsync_RelaySwitchOff_IsClosedWithoutAskingTheBroker()
    {
        // Arrange
        _relaySwitch.IsRelayEnabledAsync(Arg.Any<CancellationToken>()).Returns(false);
        _publisher.CanPublish.Returns(true);

        // Act
        var enabled = await Gate().IsRelayEnabledAsync(TestContext.Current.CancellationToken);

        // Assert
        enabled.Should().BeFalse();
        _ = _publisher.DidNotReceive().CanPublish;
    }

    [Fact]
    public async Task IsRelayEnabledAsync_BrokerComesBack_OpensOnTheNextTick()
    {
        // Arrange
        _relaySwitch.IsRelayEnabledAsync(Arg.Any<CancellationToken>()).Returns(true);
        _publisher.CanPublish.Returns(false, true);
        var gate = Gate();
        var whileDown = await gate.IsRelayEnabledAsync(TestContext.Current.CancellationToken);

        // Act
        var onceBack = await gate.IsRelayEnabledAsync(TestContext.Current.CancellationToken);

        // Assert
        (whileDown, onceBack).Should().Be((false, true));
    }

    private BrokerOutboxRelayGate Gate() => new(
        _relaySwitch,
        _publisher,
        new EndatixOutboxRelayGate.PauseState(),
        NullLogger<BrokerOutboxRelayGate>.Instance);
}
