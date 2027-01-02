using Endatix.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.Infrastructure.BrokerDelivery;

/// <summary>A broker the broker delivery tests run against: its queues are created by the test, as infrastructure would.</summary>
public interface ITestBroker
{
    /// <summary>Settings the host needs to reach the broker.</summary>
    IReadOnlyDictionary<string, string?> Settings { get; }

    /// <summary>Registers the host's <see cref="IMessagePublisher"/> on this broker.</summary>
    void Register(IServiceCollection services);

    /// <summary>Drops every queue and creates <paramref name="queues"/>, empty.</summary>
    Task ResetQueuesAsync(IReadOnlyCollection<string> queues, CancellationToken cancellationToken);

    /// <summary>Creates one more queue, empty.</summary>
    Task CreateQueueAsync(string queue, CancellationToken cancellationToken);

    /// <summary>Takes every event waiting in <paramref name="queue"/>.</summary>
    Task<IReadOnlyList<CloudEvent>> TakeAllAsync(string queue, CancellationToken cancellationToken);
}
