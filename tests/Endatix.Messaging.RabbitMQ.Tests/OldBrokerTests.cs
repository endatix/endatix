using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Messaging.RabbitMQ.Tests;

public sealed class OldBrokerTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public static TheoryData<string> Operations => ["consume", "redrive", "ensure"];

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Start_BrokerOlderThan43_RefusesWithTheVersion(string operation)
    {
        // Arrange
        await using var management = StubManagementApi.Start("3.13.7");
        await using var product = Product(management.ApiUri);

        // Act
        var start = () => StartAsync(product, operation);

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage("RabbitMQ '3.13.7' is not supported*4.3 or later*");
    }

    [Fact]
    public async Task Consume_ManagementUriWithoutApiPath_SaysWhereTheApiWasNotFound()
    {
        // Arrange
        await using var management = StubManagementApi.Start("4.4.2");
        await using var product = Product(management.Root);

        // Act
        var start = () => StartAsync(product, "consume");

        // Assert
        await start.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage($"*management API is not at '{management.Root}'*ManagementUri must be its address, ending in /api/.");
    }

    private static Task StartAsync(ServiceProvider product, string operation) => operation switch
    {
        "consume" => product.GetRequiredService<IMessageConsumer>()
            .ConsumeAsync(new("queue", 1, TestMessages.Patience), (_, _) => Task.FromResult(Outcome.Done), Cancellation),
        "redrive" => product.GetRequiredService<IDeadLetterAdmin>().RedriveAsync("queue", Cancellation),
        _ => product.GetRequiredService<IQueueSetup>().EnsureAsync(new("queue", 2), Cancellation)
    };

    // The broker itself is never reached: the version is checked before any connection is opened.
    private static ServiceProvider Product(string managementUri) => new ServiceCollection()
        .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Endatix:Messaging:RabbitMq:ConnectionString"] = "amqp://user:password@127.0.0.1:1/",
            ["Endatix:Messaging:RabbitMq:ManagementUri"] = managementUri
        }).Build())
        .AddLogging()
        .AddRabbitMqMessaging()
        .BuildServiceProvider();

    /// <summary>A management API at <c>/api/</c> that knows only the broker's version, and has no queues.</summary>
    private sealed class StubManagementApi : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly byte[] _overview;
        private Task _serving = Task.CompletedTask;

        private StubManagementApi(string version, int port)
        {
            _overview = Encoding.UTF8.GetBytes($$"""{"rabbitmq_version":"{{version}}"}""");
            Root = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(Root);
        }

        internal string Root { get; }

        internal string ApiUri => $"{Root}api/";

        internal static StubManagementApi Start(string version)
        {
            for (var attempt = 1; ; attempt++)
            {
                var stub = new StubManagementApi(version, FreePort());
                try
                {
                    stub._listener.Start();
                    stub._serving = stub.ServeAsync();
                    return stub;
                }
                // The free port can be taken by another test between finding it and listening on it.
                catch (HttpListenerException) when (attempt < 5)
                {
                    stub._listener.Close();
                }
            }
        }

        private static int FreePort()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }
                await AnswerAsync(context);
            }
        }

        private async Task AnswerAsync(HttpListenerContext context)
        {
            var isOverview = context.Request.Url?.AbsolutePath == "/api/overview";
            context.Response.StatusCode = isOverview ? 200 : 404;
            context.Response.ContentType = "application/json";
            if (isOverview)
            {
                await context.Response.OutputStream.WriteAsync(_overview, Cancellation);
            }
            context.Response.Close();
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _serving;
            _listener.Close();
        }
    }
}
