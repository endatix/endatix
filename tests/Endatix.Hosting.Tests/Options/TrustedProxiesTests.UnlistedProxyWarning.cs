using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Endatix.Hosting.Tests.Options;

public partial class TrustedProxiesTests
{
    private const int REPORTED_ADDRESS_LIMIT = 16;

    [Theory]
    [InlineData(PROXY, OTHER_PROXY, OTHER_PROXY)]
    [InlineData(PROXY, "::ffff:10.0.0.2", OTHER_PROXY)]
    [InlineData("10.1.0.0/16", "10.2.0.1", "10.2.0.1")]
    [InlineData(PROXY, "2001:db8::9", "2001:db8::9")]
    public async Task Warning_ForAnUnlistedAddressThatForwards_NamesItAndTheSetting(
        string list, string peer, string named)
    {
        // Arrange
        await using var app = WarningApp.Create(list);

        // Act
        await app.SendAsync(new(peer, VISITOR));

        // Assert
        var (level, message) = app.Entries.Should().ContainSingle().Subject;
        level.Should().Be(LogLevel.Warning);
        message.Should().Contain($" {named},").And.Contain(KEY).And.NotContain(VISITOR);
    }

    [Theory]
    [InlineData(PROXY, PROXY, VISITOR)]
    [InlineData(PROXY, "::ffff:10.0.0.1", VISITOR)]
    [InlineData(PROXY, PROXY, "nonsense")]
    [InlineData(PROXY, PROXY, "198.51.100.9, " + VISITOR)]
    [InlineData("10.0.0.0/24", OTHER_PROXY, VISITOR)]
    [InlineData(PROXY, OTHER_PROXY, null)]
    [InlineData("none", OTHER_PROXY, VISITOR)]
    public async Task Warning_ForAListedProxyNoHeaderOrNone_IsNotLogged(string list, string peer, string? forwardedFor)
    {
        // Arrange
        await using var app = WarningApp.Create(list);

        // Act
        await app.SendAsync(new(peer, forwardedFor));

        // Assert
        app.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task Warning_WithoutAList_IsNotLogged()
    {
        // Arrange
        await using var app = WarningApp.Create("");

        // Act
        await app.SendAsync(new(OTHER_PROXY, VISITOR));

        // Assert: only the notice that the setting is not set.
        app.Entries.Should().ContainSingle().Which.Message.Should().Contain("is not set");
    }

    [Fact]
    public async Task Warning_ForRepeatedRequests_IsLoggedOncePerHourWindow()
    {
        // Arrange
        await using var app = WarningApp.Create(PROXY);

        // Act
        await app.SendAsync(new(OTHER_PROXY, VISITOR));
        app.Time.Advance(TimeSpan.FromMinutes(59));
        await app.SendAsync(new(OTHER_PROXY, VISITOR));
        var withinTheHour = app.Entries.Count;
        app.Time.Advance(TimeSpan.FromMinutes(1));
        await app.SendAsync(new(OTHER_PROXY, VISITOR));

        // Assert
        withinTheHour.Should().Be(1);
        app.Entries.Should().HaveCount(2);
    }

    [Fact]
    public async Task Warning_ForManyAddresses_StopsAtTheLimitAndSaysSoOnce()
    {
        // Arrange
        await using var app = WarningApp.Create(PROXY);
        var peers = Enumerable.Range(1, 200).Select(i => $"192.0.2.{i}").ToArray();

        // Act
        foreach (var peer in peers)
        {
            await app.SendAsync(new(peer, VISITOR));
        }

        var firstHour = app.Entries.ToArray();
        app.Time.Advance(TimeSpan.FromHours(1));
        await app.SendAsync(new(peers[^1], VISITOR));

        // Assert
        firstHour.Should().HaveCount(REPORTED_ADDRESS_LIMIT + 1);
        firstHour[^1].Level.Should().Be(LogLevel.Warning);
        firstHour[^1].Message.Should().Contain("more addresses").And.Contain(KEY);
        app.Entries.Should().HaveCount(REPORTED_ADDRESS_LIMIT + 2);
        app.Entries[^1].Message.Should().Contain($" {peers[^1]},");
    }

    [Fact]
    public async Task Warning_ForParallelRequestsFromOneAddress_IsLoggedOnce()
    {
        // Arrange
        await using var app = WarningApp.Create(PROXY);

        // Act
        await Parallel.ForEachAsync(
            Enumerable.Range(0, 500),
            TestContext.Current.CancellationToken,
            async (_, _) => await app.SendAsync(new(OTHER_PROXY, VISITOR)));

        // Assert
        app.Entries.Should().ContainSingle();
    }

    [Theory]
    [InlineData(PROXY, 0)]
    [InlineData(OTHER_PROXY, 1)]
    public async Task Warning_AfterForwardingRegisteredEarlier_JudgesTheConnectionAddress(string peer, int warnings)
    {
        // Arrange: ASPNETCORE_FORWARDEDHEADERS_ENABLED registers its filter before Endatix and rewrites the address.
        await using var app = WarningApp.Create(
            PROXY,
            services => services.AddTransient<IStartupFilter, EarlierForwardingStartupFilter>());

        // Act
        await app.SendAsync(new(peer, "198.51.100.9, " + VISITOR));

        // Assert
        app.Entries.Should().HaveCount(warnings);
    }

    private sealed class EarlierForwardingStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.UseForwardedHeaders();
            next(app);
        };
    }

    /// <summary>One pipeline for many requests: the throttle lives as long as the pipeline.</summary>
    private sealed class WarningApp : IAsyncDisposable
    {
        private readonly LogCapture _log;
        private readonly ServiceProvider _provider;
        private readonly RequestDelegate _pipeline;

        private WarningApp(LogCapture log, ServiceProvider provider, FakeTimeProvider time)
        {
            _log = log;
            _provider = provider;
            _pipeline = BuildPipeline(provider, _ => Task.CompletedTask);
            Time = time;
        }

        public FakeTimeProvider Time { get; }

        public List<(LogLevel Level, string Message)> Entries => _log.Entries;

        public static WarningApp Create(string list, Action<IServiceCollection>? registerFirst = null)
        {
            LogCapture log = new();
            FakeTimeProvider time = new();
            ServiceCollection services = new();
            registerFirst?.Invoke(services);
            AddReverseProxy(services, isDevelopment: false, new() { [KEY] = list });
            services
                .AddSingleton<TimeProvider>(time)
                .AddLogging(logging => logging.AddProvider(log));
            var provider = services.BuildServiceProvider();

            return new WarningApp(log, provider, time);
        }

        public async Task SendAsync(SentRequest sent)
        {
            DefaultHttpContext context = new() { RequestServices = _provider };
            context.Connection.RemoteIpAddress = IPAddress.Parse(sent.Peer);
            if (sent.ForwardedFor is not null)
            {
                context.Request.Headers["X-Forwarded-For"] = sent.ForwardedFor;
            }

            await _pipeline(context);
        }

        public ValueTask DisposeAsync() => _provider.DisposeAsync();
    }
}
