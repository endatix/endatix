using Endatix.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>
/// Refuses to start a host that picked broker delivery without registering a broker: with no switch back to the job
/// queue, its outbox would never be delivered.
/// </summary>
internal sealed class BrokerOutboxDeliveryStartupCheck(IServiceProviderIsService registeredServices) : IHostedService
{
    public const string NO_BROKER_MESSAGE =
        "The host delivers the outbox through a message broker (UseBrokerOutboxDelivery), but no IMessagePublisher is " +
        "registered. Register a transport, such as AddRabbitMqMessaging(), or remove UseBrokerOutboxDelivery to deliver " +
        "to the job queue.";

    public Task StartAsync(CancellationToken cancellationToken) =>
        registeredServices.IsService(typeof(IMessagePublisher))
            ? Task.CompletedTask
            : throw new InvalidOperationException(NO_BROKER_MESSAGE);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
