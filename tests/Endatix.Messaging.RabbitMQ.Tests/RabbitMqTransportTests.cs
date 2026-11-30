using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Configurations;
using Endatix.Messaging.RabbitMQ;
using Testcontainers.RabbitMq;

namespace Endatix.Messaging.Tests;

[CollectionDefinition(nameof(RabbitMqFixture))]
public sealed class RabbitMqCollection : ICollectionFixture<RabbitMqFixture>;

public sealed class RabbitMqFixture : IAsyncLifetime
{
    private static readonly string[] _publishedPorts = ["5672/tcp", "15672/tcp"];
    public RabbitMqContainer Broker { get; } = new RabbitMqBuilder("rabbitmq:4.4-management")
        .WithPortBinding(15672, true)
        .WithCreateParameterModifier(parameters =>
        {
            var ports = parameters.HostConfig?.PortBindings;
            Assert.NotNull(ports);
            foreach (var port in _publishedPorts)
            {
                ports[port] = [new PortBinding { HostIP = "127.0.0.1", HostPort = "" }];
            }
        })
        .WithStartupCallback(VerifyBindingsAsync)
        .Build();
    public HttpClient Management { get; private set; } = new();
    public Uri Endpoint => new(Broker.GetConnectionString());

    public async ValueTask InitializeAsync()
    {
        try
        {
            await Broker.StartAsync(TestContext.Current.CancellationToken);
        }
        catch
        {
            await Broker.DisposeAsync();
            throw;
        }
        Management.Dispose();
        Management = new HttpClient { BaseAddress = new UriBuilder("http", Broker.Hostname, Broker.GetMappedPublicPort(15672), "api/").Uri };
        Management.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(Endpoint.UserInfo))));
    }

    private static async Task VerifyBindingsAsync(RabbitMqContainer broker, CancellationToken token)
    {
        using var docker = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(Guid.Empty).Build();
        var inspection = await docker.Containers.InspectContainerAsync(broker.Id, token);
        var ports = inspection.NetworkSettings?.Ports;
        Assert.NotNull(ports);
        foreach (var port in _publishedPorts)
        {
            var bindings = ports[port];
            Assert.NotEmpty(bindings);
            Assert.All(bindings, binding =>
                Assert.True(IPAddress.TryParse(binding.HostIP, out var ip) && IPAddress.IsLoopback(ip),
                    $"Expected loopback for {port}, got '{binding.HostIP}'."));
        }
    }

    public async ValueTask DisposeAsync()
    {
        Management.Dispose();
        await Broker.DisposeAsync();
    }
}

[Collection(nameof(RabbitMqFixture))]
public sealed class RabbitMqTransportTests(RabbitMqFixture fixture) : TransportContractTests
{
    protected override bool IsDurable => true;
    protected override IMessageTransport Open() => new RabbitMqTransport(fixture.Endpoint, management: fixture.Management);
    protected override IDeadLetterAdmin DeadLetters(IMessageTransport transport) => (IDeadLetterAdmin)transport;

    protected override ProcessStartInfo HoldingConsumer(string queue)
    {
        var start = new ProcessStartInfo("dotnet");
        // The helper shares the test output directory, including libraries supplied by the test host's shared framework.
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(Path.ChangeExtension(typeof(RabbitMqTransportTests).Assembly.Location, ".runtimeconfig.json"));
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "HoldingConsumer.dll"));
        start.ArgumentList.Add(queue);
        start.Environment["BROKER_URI"] = fixture.Broker.GetConnectionString();
        return start;
    }
}
