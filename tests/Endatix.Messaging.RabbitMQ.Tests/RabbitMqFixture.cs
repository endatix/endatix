using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;

namespace Endatix.Messaging.RabbitMQ.Tests;

/// <summary>
/// A broker with two users: the owner, who creates the queues as infrastructure does, and the worker the product connects
/// as, who may only read and write and has the <c>management</c> tag.
/// </summary>
public sealed class RabbitMqFixture : IAsyncLifetime
{
    internal const string WORKER_PASSWORD = "wörker/secret";
    internal const string WORKER = "worker";
    private const int MANAGEMENT_PORT = 15672;
    private static readonly TimeSpan _defaultConsumerTimeout = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The largest message the broker takes, lowered from 16 MiB so a test can make it close a channel. It is read only at
    /// startup.
    /// </summary>
    internal const int MAX_MESSAGE_SIZE = 65536;

    private readonly RabbitMqContainer _broker = new RabbitMqBuilder("rabbitmq:4.4-management")
        .WithPortBinding(MANAGEMENT_PORT, assignRandomHostPort: true)
        .WithEnvironment("RABBITMQ_SERVER_ADDITIONAL_ERL_ARGS", $"-rabbit max_message_size {MAX_MESSAGE_SIZE}")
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
    internal Task ControlAsync(params string[] arguments) => ControlAsync(TestContext.Current.CancellationToken, arguments);

    private async Task ControlAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        var result = await _broker.ExecAsync(["rabbitmqctl", .. arguments], cancellationToken);
        result.ExitCode.Should().Be(0, result.Stderr);
    }

    /// <summary>How many channels the user has open now, as the broker itself counts them.</summary>
    internal async Task<int> CountChannelsAsync(string user)
    {
        var result = await _broker.ExecAsync(["rabbitmqctl", "-q", "list_channels", "user"], TestContext.Current.CancellationToken);
        result.ExitCode.Should().Be(0, result.Stderr);
        return result.Stdout.Split('\n', StringSplitOptions.TrimEntries).Count(line => line == user);
    }

    // The broker is shared by the tests of a class, so each change below is undone when its result is disposed, also
    // when the test fails or is cancelled. Otherwise one failure would show up in every later test.

    /// <summary>Freezes the broker: its connections stay open, but it answers nothing until the result is disposed.</summary>
    internal async Task<IAsyncDisposable> FreezeAsync()
    {
        await _broker.PauseAsync(TestContext.Current.CancellationToken);
        return new BrokerRestore(UnfreezeAsync);
    }

    private async Task UnfreezeAsync()
    {
        try
        {
            await _broker.UnpauseAsync(CancellationToken.None);
        }
        catch (HttpRequestException)
        {
            // Podman closes an idle API connection after 5 seconds, about as long as these tests keep the broker frozen,
            // so the request can meet a connection that is just closing.
            await _broker.UnpauseAsync(CancellationToken.None);
        }
    }

    /// <summary>Stops the broker application, the container keeps running, until the result is disposed.</summary>
    internal async Task<IAsyncDisposable> StopAppAsync()
    {
        await ControlAsync("stop_app");
        return new BrokerRestore(() => ControlAsync(CancellationToken.None, "start_app"));
    }

    /// <summary>Leaves the broker so little memory that it stops reading from publishers, until the result is disposed.</summary>
    internal async Task<IAsyncDisposable> BlockPublishersAsync()
    {
        await ControlAsync("set_vm_memory_high_watermark", "absolute", "1MB");
        return new BrokerRestore(() => ControlAsync(CancellationToken.None, "set_vm_memory_high_watermark", "0.6"));
    }

    /// <summary>Sets the broker's consumer timeout for consumers that start from now on, until the result is disposed.</summary>
    internal async Task<IAsyncDisposable> LimitConsumerTimeoutAsync(TimeSpan timeout)
    {
        await SetConsumerTimeoutAsync(timeout, TestContext.Current.CancellationToken);
        return new BrokerRestore(() => SetConsumerTimeoutAsync(_defaultConsumerTimeout, CancellationToken.None));
    }

    private Task SetConsumerTimeoutAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        ControlAsync(cancellationToken, "eval", $"application:set_env(rabbit, consumer_timeout, {(long)timeout.TotalMilliseconds}).");

    /// <summary>The arguments the queue was declared with, as the management API reports them.</summary>
    internal async Task<Dictionary<string, string>> ReadArgumentsAsync(string queue) =>
        (await DescribeAsync(queue)).GetProperty("arguments").EnumerateObject()
            .ToDictionary(argument => argument.Name, argument => argument.Value.ToString());

    /// <summary>Sets a policy on one queue, and returns once the queue applies it.</summary>
    internal async Task SetPolicyAsync(string queue, string definition)
    {
        await ControlAsync("set_policy", "--apply-to", "quorum_queues", queue, $"^{queue}$", definition);
        await TestMessages.UntilAsync(async () =>
            (await DescribeAsync(queue)).TryGetProperty("effective_policy_definition", out var policy)
            && policy.ValueKind == JsonValueKind.Object && policy.EnumerateObject().Any());
    }

    private async Task<JsonElement> DescribeAsync(string queue)
    {
        using var client = OwnerManagementClient();
        return await client.GetFromJsonAsync<JsonElement>($"queues/%2F/{Uri.EscapeDataString(queue)}?disable_stats=true",
            TestContext.Current.CancellationToken);
    }

    /// <summary>Imports a definitions file through the management API, as infrastructure can.</summary>
    internal async Task ImportDefinitionsAsync(string definitions)
    {
        using var client = OwnerManagementClient();
        using var body = new StringContent(definitions, Encoding.UTF8, "application/json");
        var response = await client.PostAsync("definitions", body, TestContext.Current.CancellationToken);
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private HttpClient OwnerManagementClient()
    {
        var owner = new Uri(_broker.GetConnectionString());
        var client = new HttpClient { BaseAddress = new($"{ManagementUri}/") };
        client.DefaultRequestHeaders.Authorization = new("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(owner.UserInfo))));
        return client;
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

    /// <summary>Closes every connection of the user, as a network failure would.</summary>
    internal Task CloseConnectionsAsync(string user) => ControlAsync("close_all_user_connections", user, "closed by a test");

    internal RabbitMqTestTransport Open(ILoggerProvider? logs = null, Dictionary<string, string?>? settings = null) =>
        new(this, CreateProduct(settings, logs));

    public ValueTask DisposeAsync() => _broker.DisposeAsync();
}

/// <summary>
/// Undoes one change to the broker. A test may undo it early; after a restore that succeeded, disposing again does nothing,
/// and after one that failed, it tries again.
/// </summary>
internal sealed class BrokerRestore(Func<Task> restore) : IAsyncDisposable
{
    private bool _restored;

    public async ValueTask DisposeAsync()
    {
        if (!_restored)
        {
            await restore();
            _restored = true;
        }
    }
}

[CollectionDefinition(nameof(RabbitMqCollection))]
public sealed class RabbitMqCollection : ICollectionFixture<RabbitMqFixture>;
