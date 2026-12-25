using Endatix.Messaging.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;

namespace Endatix.Messaging.RabbitMQ.Tests;

/// <summary>
/// A broker with two users: the owner, who creates the queues, and the worker the product connects as, who may only read
/// and write and has the <c>management</c> tag.
/// </summary>
public sealed class RabbitMqFixture : IAsyncLifetime
{
    internal const string WORKER_PASSWORD = "wörker/secret";
    private const string WORKER = "worker";
    private const int MANAGEMENT_PORT = 15672;

    private readonly RabbitMqContainer _broker = new RabbitMqBuilder("rabbitmq:4.4-management")
        .WithPortBinding(MANAGEMENT_PORT, assignRandomHostPort: true)
        .Build();

    internal string ManagementUri => $"http://{_broker.Hostname}:{_broker.GetMappedPublicPort(MANAGEMENT_PORT)}/api";

    /// <summary>What a host sets to connect as the worker.</summary>
    internal Dictionary<string, string?> Settings => new()
    {
        [$"{RabbitMqOptions.SECTION_NAME}:{nameof(RabbitMqOptions.ConnectionString)}"] = ConnectionString(WORKER, WORKER_PASSWORD),
        [$"{RabbitMqOptions.SECTION_NAME}:{nameof(RabbitMqOptions.ManagementUri)}"] = ManagementUri
    };

    internal string ConnectionString(string user, string password) =>
        $"amqp://{user}:{Uri.EscapeDataString(password)}@{_broker.Hostname}:{_broker.GetMappedPublicPort(RabbitMqBuilder.RabbitMqPort)}/";

    public async ValueTask InitializeAsync()
    {
        await _broker.StartAsync(TestContext.Current.CancellationToken);
        await AddUserAsync(WORKER, WORKER_PASSWORD);
        await ControlAsync("set_user_tags", WORKER, "management");
    }

    internal async Task AddUserAsync(string user, string password)
    {
        await ControlAsync("add_user", user, password);
        await ControlAsync("set_permissions", user, "^$", ".*", ".*");
    }

    /// <summary>Runs <c>rabbitmqctl</c> on the broker.</summary>
    internal async Task ControlAsync(params string[] arguments)
    {
        var result = await _broker.ExecAsync(["rabbitmqctl", .. arguments], TestContext.Current.CancellationToken);
        result.ExitCode.Should().Be(0, result.Stderr);
    }

    /// <summary>Freezes the broker: its connections stay open, but it answers nothing until it is unfrozen.</summary>
    internal Task FreezeAsync() => _broker.PauseAsync(TestContext.Current.CancellationToken);

    internal async Task UnfreezeAsync()
    {
        try
        {
            await _broker.UnpauseAsync(TestContext.Current.CancellationToken);
        }
        catch (HttpRequestException)
        {
            // Podman closes an idle API connection after 5 seconds, about as long as these tests keep the broker frozen,
            // so the request can meet a connection that is just closing. A broker left frozen would fail the next tests.
            await _broker.UnpauseAsync(TestContext.Current.CancellationToken);
        }
    }

    internal Task<IConnection> ConnectAsOwnerAsync() =>
        new ConnectionFactory { Uri = new(_broker.GetConnectionString()) }.CreateConnectionAsync(TestContext.Current.CancellationToken);

    /// <summary>The product as a host registers it.</summary>
    internal ServiceProvider CreateProduct(Dictionary<string, string?>? settings = null, ILoggerProvider? logs = null) =>
        new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings ?? Settings).Build())
            .AddLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Trace);
                if (logs is not null)
                {
                    logging.AddProvider(logs);
                }
            })
            .AddRabbitMqMessaging()
            .BuildServiceProvider(validateScopes: true);

    internal RabbitMqTestTransport Open(ILoggerProvider? logs = null) => new(this, CreateProduct(logs: logs));

    public ValueTask DisposeAsync() => _broker.DisposeAsync();
}

[CollectionDefinition(nameof(RabbitMqCollection))]
public sealed class RabbitMqCollection : ICollectionFixture<RabbitMqFixture>;
