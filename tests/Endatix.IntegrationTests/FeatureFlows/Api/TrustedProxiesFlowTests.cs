extern alias EndatixWebHost;

using System.Collections.Concurrent;
using System.Net;
using Endatix.Framework.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.IntegrationTests;

/// <summary>
/// The client address a request limit counts by, on the real host with proxies listed. The public tenant route allows
/// 20 requests a minute for each client.
/// </summary>
[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P1")]
public sealed class TrustedProxiesFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private const int LIMIT = 20;
    private const string PROXY = "10.0.2.5";
    private const string VISITOR = "203.0.113.10";
    private const string OTHER_VISITOR = "203.0.113.11";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Visitors_behind_a_listed_proxy_are_counted_apart(bool frameworkForwarding)
    {
        // Arrange
        await using var host = Host(PROXY, frameworkForwarding);
        using var client = host.CreateClient();

        // Act
        var visitor = await SendOnePastTheLimitAsync(client, PROXY, VISITOR);
        var other = await SendAsync(client, PROXY, OTHER_VISITOR);

        // Assert
        visitor.Should().Be(HttpStatusCode.TooManyRequests);
        other.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(PROXY, "192.0.2.9", false)]
    [InlineData(PROXY, "192.0.2.9", true)]
    [InlineData("none", PROXY, false)]
    public async Task A_caller_that_is_not_a_listed_proxy_is_counted_by_its_own_address(
        string list, string caller, bool frameworkForwarding)
    {
        // Arrange
        await using var host = Host(list, frameworkForwarding);
        using var client = host.CreateClient();

        // Act
        await SendOnePastTheLimitAsync(client, caller, VISITOR);
        var sameCaller = await SendAsync(client, caller, OTHER_VISITOR);

        // Assert
        sameCaller.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_a_caller_that_is_not_listed_is_warned_about(bool frameworkForwarding)
    {
        // Arrange
        const string unlisted = "192.0.2.9";
        using UnlistedProxyWarnings warnings = new();
        await using var host = Host(PROXY, frameworkForwarding)
            .WithWebHostBuilder(builder => builder.ConfigureLogging(logging => logging.AddProvider(warnings)));
        using var client = host.CreateClient();

        // Act
        await SendAsync(client, PROXY, "198.51.100.9, " + VISITOR);
        await SendAsync(client, unlisted, VISITOR);

        // Assert
        warnings.Messages.Should().ContainSingle().Which.Should().Contain(unlisted);
    }

    /// <param name="trustedProxies">The list the host runs with.</param>
    /// <param name="frameworkForwarding">ASPNETCORE_FORWARDEDHEADERS_ENABLED, as the host reads it.</param>
    private WebApplicationFactory<EndatixWebHost::Program> Host(string trustedProxies, bool frameworkForwarding) =>
        new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Database.Provider)
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Endatix:Hosting:ReverseProxy:TrustedProxies", trustedProxies);
                builder.UseSetting("ForwardedHeaders_Enabled", frameworkForwarding.ToString());
                builder.ConfigureTestServices(services =>
                    services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter, PeerAddressStartupFilter>()));
            });

    private static async Task<HttpStatusCode> SendOnePastTheLimitAsync(HttpClient client, string peer, string forwardedFor)
    {
        var status = HttpStatusCode.OK;
        for (var i = 0; i <= LIMIT; i++)
        {
            status = await SendAsync(client, peer, forwardedFor);
        }

        return status;
    }

    private static async Task<HttpStatusCode> SendAsync(HttpClient client, string peer, string forwardedFor)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "/api/public/tenants/zzzzzzzz");
        request.Headers.Add(PeerAddressStartupFilter.HEADER, peer);
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        return response.StatusCode;
    }

    private sealed class UnlistedProxyWarnings : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IEnumerable<string> Messages => _messages;

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == EndatixEventIds.Hosting.TRUSTED_PROXY_UNLISTED)
            {
                _messages.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>TestServer has no connection, so the test names the address the connection comes from.</summary>
    private sealed class PeerAddressStartupFilter : IStartupFilter
    {
        public const string HEADER = "X-Test-Peer";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, continuation) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers[HEADER].ToString());
                return continuation(context);
            });
            next(app);
        };
    }
}
