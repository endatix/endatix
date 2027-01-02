using System.Net;
using Endatix.Framework.Configuration;
using Endatix.Framework.Hosting;
using Endatix.Hosting.Options;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Hosting.Tests.Options;

public partial class TrustedProxiesTests
{
    private const string KEY = "Endatix:Hosting:ReverseProxy:TrustedProxies";
    private const string PROXY = "10.0.0.1";
    private const string OTHER_PROXY = "10.0.0.2";
    private const string VISITOR = "203.0.113.7";

    [Theory]
    [InlineData("10.0.0.1", "10.0.0.1", "")]
    [InlineData(" 10.0.0.1 , ,2001:db8::1,", "10.0.0.1 2001:db8::1", "")]
    [InlineData("[2001:db8::1]", "2001:db8::1", "")]
    [InlineData("::ffff:10.0.0.1", "10.0.0.1", "")]
    [InlineData("10.0.0.5/8", "", "10.0.0.0/8")]
    [InlineData("172.16.0.0/12,fd00::/8,[fc00::]/7", "", "172.16.0.0/12 fd00::/8 fc00::/7")]
    [InlineData("127.0.0.1,::1,10.1.0.0/16", "127.0.0.1 ::1", "10.1.0.0/16")]
    public void Parse_ListedEntries_AreAddressesAndNetworks(string value, string addresses, string networks)
    {
        // Act
        var proxies = TrustedProxies.Parse(value);

        // Assert
        proxies.Should().NotBeNull();
        string.Join(' ', proxies!.Addresses).Should().Be(addresses);
        string.Join(' ', proxies.Networks).Should().Be(networks);
        proxies.IsNone.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" , ")]
    public void Parse_BlankValue_IsUnset(string? value) => TrustedProxies.Parse(value).Should().BeNull();

    [Theory]
    [InlineData("none")]
    [InlineData(" None ,")]
    public void Parse_None_ListsNoProxy(string value) => TrustedProxies.Parse(value)!.IsNone.Should().BeTrue();

    [Theory]
    [InlineData("none,10.0.0.1")]
    [InlineData("proxy.internal")]
    [InlineData("10")]
    [InlineData("010.0.0.1")]
    [InlineData("10.0.0.1:443")]
    [InlineData("[::1]:443")]
    [InlineData("[10.0.0.1]")]
    [InlineData("fe80::1%1")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/8/8")]
    [InlineData("10.0.0.0/")]
    [InlineData("10.0.0.0/+8")]
    [InlineData("10.0.0.0/ 8")]
    [InlineData("::ffff:10.0.0.0/104")]
    [InlineData("10.0.0.1;10.0.0.2")]
    [InlineData("10.0.0.1 10.0.0.2")]
    public void Parse_InvalidEntry_NamesTheSettingAndTheEntry(string value)
    {
        // Act
        var parse = () => TrustedProxies.Parse(value);

        // Assert
        parse.Should().Throw<InvalidOperationException>().WithMessage($"*{KEY}*{value.Split(',')[0]}*");
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("10.0.0.0/0")]
    [InlineData("::/0")]
    public void Parse_NetworkOfEveryAddress_IsRefused(string value)
    {
        // Act
        var parse = () => TrustedProxies.Parse(value);

        // Assert
        parse.Should().Throw<InvalidOperationException>().WithMessage($"*{KEY}*{value}*every address*");
    }

    [Theory]
    [InlineData(false, ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto)]
    [InlineData(true, ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
        | ForwardedHeaders.XForwardedHost | ForwardedHeaders.XForwardedPrefix)]
    public void Options_WithAList_TrustExactlyTheListAtAnyDepth(bool enabled, ForwardedHeaders headers)
    {
        // Arrange
        using var provider = CreateProvider(isDevelopment: true, new()
        {
            [KEY] = "10.0.0.1,10.1.0.0/16",
            ["Endatix:Hosting:ReverseProxy:Enabled"] = enabled.ToString(),
        });

        // Act
        var options = provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

        // Assert
        options.ForwardedHeaders.Should().Be(headers);
        options.ForwardLimit.Should().BeNull();
        options.KnownProxies.Should().Equal(IPAddress.Parse(PROXY));
        options.KnownIPNetworks.Should().Equal(System.Net.IPNetwork.Parse("10.1.0.0/16"));
    }

    [Fact]
    public void Options_WithAList_WinOverOptionsConfiguredEarlierOrLater()
    {
        // Arrange
        using var provider = CreateProvider(
            isDevelopment: false,
            new() { [KEY] = PROXY },
            services => services.Configure<ForwardedHeadersOptions>(options =>
            {
                options.KnownProxies.Clear();
                options.KnownIPNetworks.Clear();
            }));

        // Act
        var options = provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

        // Assert
        options.KnownProxies.Should().Equal(IPAddress.Parse(PROXY));
    }

    [Fact]
    public void Options_WithNone_ForwardNothing()
    {
        // Arrange
        using var provider = CreateProvider(isDevelopment: true, new()
        {
            [KEY] = "none",
            ["Endatix:Hosting:ReverseProxy:Enabled"] = "true",
        });

        // Act
        var options = provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

        // Assert
        options.ForwardedHeaders.Should().Be(ForwardedHeaders.None);
    }

    [Theory]
    [InlineData(PROXY, PROXY, VISITOR, VISITOR)]
    [InlineData(PROXY, "::ffff:10.0.0.1", VISITOR, VISITOR)]
    [InlineData(PROXY, PROXY, "198.51.100.9, " + VISITOR, VISITOR)]
    [InlineData(PROXY, PROXY, "198.51.100.9, " + VISITOR + ":50123", VISITOR)]
    [InlineData(PROXY, "127.0.0.1", VISITOR, "127.0.0.1")]
    [InlineData(PROXY, "::1", VISITOR, "::1")]
    [InlineData(PROXY + "," + OTHER_PROXY, PROXY, VISITOR + ", " + OTHER_PROXY, VISITOR)]
    [InlineData("10.0.0.0/24", PROXY, VISITOR + ", 10.0.0.3, " + OTHER_PROXY, VISITOR)]
    [InlineData("2001:db8::1", "2001:db8::1", "2001:db8:1::7", "2001:db8:1::7")]
    [InlineData(PROXY, PROXY, "nonsense", PROXY)]
    [InlineData(PROXY, PROXY, null, PROXY)]
    [InlineData(PROXY, OTHER_PROXY, VISITOR, OTHER_PROXY)]
    [InlineData("::/80", "::ffff:10.0.0.1", VISITOR, "::ffff:10.0.0.1")]
    [InlineData("none", PROXY, VISITOR, PROXY)]
    public async Task Pipeline_WithTheSettingSet_TakesTheAddressFromListedProxiesOnly(
        string list, string peer, string? forwardedFor, string expected)
    {
        // Arrange
        using var provider = CreateProvider(isDevelopment: false, new() { [KEY] = list });

        // Act
        var request = await SendAsync(provider, new(peer, forwardedFor));

        // Assert
        request.Address.Should().Be(IPAddress.Parse(expected));
        request.ForwardedFor.Should().BeNull();
    }

    [Fact]
    public async Task Pipeline_WithALongHeader_TakesTheLastUnlistedAddress()
    {
        // Arrange
        using var provider = CreateProvider(isDevelopment: false, new() { [KEY] = PROXY });
        var header = string.Join(", ", Enumerable.Repeat(OTHER_PROXY, 2000).Append(VISITOR));

        // Act
        var request = await SendAsync(provider, new(PROXY, header));

        // Assert
        request.Address.Should().Be(IPAddress.Parse(VISITOR));
    }

    [Theory]
    [InlineData(PROXY, "https")]
    [InlineData(OTHER_PROXY, "http")]
    public async Task Pipeline_WithAList_TakesTheSchemeFromListedProxiesOnly(string peer, string scheme)
    {
        // Arrange
        using var provider = CreateProvider(isDevelopment: false, new() { [KEY] = PROXY });

        // Act
        var request = await SendAsync(provider, new(peer, VISITOR, "https"));

        // Assert
        request.Scheme.Should().Be(scheme);
    }

    [Fact]
    public async Task Pipeline_WithTheSettingUnset_LeavesTheRequestAsItCame()
    {
        // Arrange
        using var provider = CreateProvider(isDevelopment: false, []);

        // Act
        var request = await SendAsync(provider, new(PROXY, VISITOR, "https"));

        // Assert
        request.Address.Should().Be(IPAddress.Parse(PROXY));
        request.ForwardedFor.Should().Be(VISITOR);
        request.Scheme.Should().Be("http");
    }

    [Theory]
    [InlineData("false", false, LogLevel.Warning)]
    [InlineData("true", false, LogLevel.Warning)]
    [InlineData("false", true, LogLevel.Information)]
    public async Task Start_WithTheSettingUnset_SaysSoOnce(string enabled, bool isDevelopment, LogLevel level)
    {
        // Arrange
        LogCapture log = new();
        using var provider = CreateProvider(
            isDevelopment,
            new() { ["Endatix:Hosting:ReverseProxy:Enabled"] = enabled },
            services => services.AddLogging(logging => logging.AddProvider(log)));

        // Act
        await SendAsync(provider, new(PROXY, VISITOR));

        // Assert
        var (entryLevel, message) = log.Entries.Should().ContainSingle().Subject;
        entryLevel.Should().Be(level);
        message.Should().Contain(KEY).And.Contain("none").And.Contain("0.10.0");
    }

    [Theory]
    [InlineData(PROXY)]
    [InlineData("none")]
    public async Task Start_WithTheSettingSet_LogsNothing(string list)
    {
        // Arrange
        LogCapture log = new();
        using var provider = CreateProvider(
            isDevelopment: false,
            new() { [KEY] = list },
            services => services.AddLogging(logging => logging.AddProvider(log)));

        // Act
        await SendAsync(provider, new(PROXY, VISITOR));

        // Assert
        log.Entries.Should().BeEmpty();
    }

    [Fact]
    public void Start_WithAnEntryThatCannotBeRead_Stops()
    {
        // Arrange
        using var provider = CreateProvider(isDevelopment: false, new() { [KEY] = "proxy.internal" });

        // Act
        var start = () => BuildPipeline(provider, _ => Task.CompletedTask);

        // Assert
        start.Should().Throw<InvalidOperationException>().WithMessage($"*{KEY}*proxy.internal*");
    }

    [Fact]
    public void Register_WithAnArray_Stops()
    {
        // Act
        var register = () => CreateProvider(isDevelopment: false, new() { [KEY + ":0"] = PROXY });

        // Assert
        register.Should().Throw<InvalidOperationException>().WithMessage($"*{KEY}*comma-separated*");
    }

    private static ServiceProvider CreateProvider(
        bool isDevelopment,
        Dictionary<string, string?> settings,
        Action<IServiceCollection>? configure = null)
    {
        ServiceCollection services = new();
        AddReverseProxy(services, isDevelopment, settings);
        configure?.Invoke(services);

        return services.BuildServiceProvider();
    }

    private static void AddReverseProxy(
        IServiceCollection services,
        bool isDevelopment,
        Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        services.AddSingleton<IAppEnvironment>(new Environment(isDevelopment));
        services.AddLogging();
        services.AddStandardEndatixOptions(configuration);
        services.AddEndatixReverseProxy(configuration);
    }

    private static RequestDelegate BuildPipeline(ServiceProvider provider, RequestDelegate last)
    {
        Action<IApplicationBuilder> configure = app => app.Run(last);
        foreach (var filter in provider.GetServices<IStartupFilter>().Reverse())
        {
            configure = filter.Configure(configure);
        }

        ApplicationBuilder app = new(provider);
        configure(app);

        return app.Build();
    }

    private static async Task<SeenRequest> SendAsync(ServiceProvider provider, SentRequest sent)
    {
        SeenRequest? seen = null;
        var pipeline = BuildPipeline(provider, context =>
        {
            seen = new SeenRequest(
                context.Connection.RemoteIpAddress,
                context.Request.Headers.TryGetValue("X-Forwarded-For", out var header) ? header.ToString() : null,
                context.Request.Scheme);
            return Task.CompletedTask;
        });

        DefaultHttpContext context = new() { RequestServices = provider };
        context.Connection.RemoteIpAddress = IPAddress.Parse(sent.Peer);
        context.Request.Scheme = "http";
        if (sent.ForwardedFor is not null)
        {
            context.Request.Headers["X-Forwarded-For"] = sent.ForwardedFor;
        }

        if (sent.ForwardedProto is not null)
        {
            context.Request.Headers["X-Forwarded-Proto"] = sent.ForwardedProto;
        }

        await pipeline(context);

        return seen!;
    }

    private sealed record SentRequest(string Peer, string? ForwardedFor, string? ForwardedProto = null);

    private sealed record SeenRequest(IPAddress? Address, string? ForwardedFor, string Scheme);

    private sealed class Environment(bool isDevelopment) : IAppEnvironment
    {
        public string EnvironmentName => isDevelopment ? "Development" : "Production";

        public bool IsDevelopment() => isDevelopment;
    }

    private sealed class LogCapture : ILoggerProvider
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) =>
            categoryName.StartsWith("Endatix", StringComparison.Ordinal)
                ? new Logger(Entries)
                : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public void Dispose()
        {
        }

        private sealed class Logger(List<(LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
