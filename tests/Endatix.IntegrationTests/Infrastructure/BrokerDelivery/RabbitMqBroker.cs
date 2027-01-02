using Endatix.Messaging;
using Endatix.Messaging.RabbitMQ;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;

namespace Endatix.IntegrationTests.Infrastructure.BrokerDelivery;

/// <summary>
/// RabbitMQ 4.4 in a container, one per test class. The test creates the queues as quorum queues, as the definitions file
/// will; the host only publishes to them.
/// </summary>
public sealed class RabbitMqBroker : ITestBroker, IAsyncLifetime
{
    private const int MANAGEMENT_PORT = 15672;

    private readonly RabbitMqContainer _container = new RabbitMqBuilder("rabbitmq:4.4-management")
        .WithPortBinding(MANAGEMENT_PORT, assignRandomHostPort: true)
        .Build();

    private readonly HashSet<string> _created = [];
    private IConnection? _connection;

    public IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        [$"{RabbitMqOptions.SECTION_NAME}:{nameof(RabbitMqOptions.ConnectionString)}"] = _container.GetConnectionString(),
        [$"{RabbitMqOptions.SECTION_NAME}:{nameof(RabbitMqOptions.ManagementUri)}"] =
            $"http://{_container.Hostname}:{_container.GetMappedPublicPort(MANAGEMENT_PORT)}/api",
    };

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync(TestContext.Current.CancellationToken);
        _connection = await new ConnectionFactory { Uri = new Uri(_container.GetConnectionString()) }
            .CreateConnectionAsync(TestContext.Current.CancellationToken);
    }

    public void Register(IServiceCollection services) => services.AddRabbitMqMessaging();

    public async Task ResetQueuesAsync(IReadOnlyCollection<string> queues, CancellationToken cancellationToken)
    {
        await using var channel = await _connection!.CreateChannelAsync(cancellationToken: cancellationToken);
        foreach (var queue in _created)
        {
            await channel.QueueDeleteAsync(queue, cancellationToken: cancellationToken);
        }

        _created.Clear();
        foreach (var queue in queues)
        {
            await CreateQueueAsync(queue, cancellationToken);
        }
    }

    public async Task CreateQueueAsync(string queue, CancellationToken cancellationToken)
    {
        await using var channel = await _connection!.CreateChannelAsync(cancellationToken: cancellationToken);
        await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: cancellationToken);
        _created.Add(queue);
    }

    public async Task<IReadOnlyList<CloudEvent>> TakeAllAsync(string queue, CancellationToken cancellationToken)
    {
        await using var channel = await _connection!.CreateChannelAsync(cancellationToken: cancellationToken);
        List<CloudEvent> events = [];
        while (await channel.BasicGetAsync(queue, autoAck: true, cancellationToken) is { } delivery)
        {
            events.Add(CloudEvent.Read(delivery.Body));
        }

        return events;
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        await _container.DisposeAsync();
    }
}
