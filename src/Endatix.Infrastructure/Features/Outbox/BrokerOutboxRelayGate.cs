using Endatix.Messaging;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>
/// Keeps the relay from claiming rows while the broker cannot take a publish, so an outage spends none of their
/// attempts: they wait in the outbox and are sent once the broker is back. A host that does not relay is never asked
/// about the broker, because reading <see cref="IMessagePublisher.CanPublish"/> connects to it.
/// </summary>
internal sealed partial class BrokerOutboxRelayGate(
    IOutboxRelayGate relaySwitch,
    IMessagePublisher publisher,
    EndatixOutboxRelayGate.PauseState pauseState,
    ILogger<BrokerOutboxRelayGate> logger) : IOutboxRelayGate
{
    public async Task<bool> IsRelayEnabledAsync(CancellationToken cancellationToken)
    {
        if (!await relaySwitch.IsRelayEnabledAsync(cancellationToken))
        {
            return false;
        }

        if (!publisher.CanPublish)
        {
            if (pauseState.EnterPaused())
            {
                LogPaused();
            }

            return false;
        }

        pauseState.Leave();
        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The outbox relay is paused: the message broker cannot take a publish now. Outbox rows wait until it can.")]
    private partial void LogPaused();
}
