using Endatix.Core.Abstractions;
using Endatix.Core.Entities.Identity;
using Endatix.Framework.FeatureFlags;
using Endatix.Framework.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using FF = Endatix.Framework.FeatureFlags.FeatureFlags;

namespace Endatix.Api.Tests.Common.FeatureFlags;

public sealed class FeatureGateTests
{
    private static ServiceCollection CreateServices(Dictionary<string, string?> configValues) =>
        CreateServices(new ConfigurationBuilder().AddInMemoryCollection(configValues).Build());

    private static ServiceCollection CreateServices(IConfiguration configuration, ILoggerProvider? logs = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            if (logs is not null)
            {
                logging.AddProvider(logs);
            }
        });
        services.AddEndatixFeatureFlags(configuration);
        services.AddScoped<ITenantContext>(_ => new TestTenantContext());
        services.AddScoped<IUserContext>(_ => new TestUserContext());

        return services;
    }

    [Fact]
    public async Task IsEnabledAsync_returns_false_when_disabled()
    {
        var services = CreateServices(new Dictionary<string, string?>
        {
            ["Endatix:FeatureFlags:ExperimentalFeatures"] = "false"
        });

        await using var provider = services.BuildServiceProvider();
        var gate = provider.GetRequiredService<IFeatureGate>();

        var enabled = await gate.IsEnabledAsync(FF.ExperimentalFeatures, TestContext.Current.CancellationToken);
        Assert.False(enabled);
    }

    [Fact]
    public async Task IsEnabledAsync_returns_true_when_enabled()
    {
        var services = CreateServices(new Dictionary<string, string?>
        {
            ["Endatix:FeatureFlags:ExperimentalFeatures"] = "true"
        });

        await using var provider = services.BuildServiceProvider();
        var gate = provider.GetRequiredService<IFeatureGate>();

        var enabled = await gate.IsEnabledAsync(FF.ExperimentalFeatures, TestContext.Current.CancellationToken);
        Assert.True(enabled);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task IsEnabledAsync_returns_false_when_feature_name_empty(string? featureName)
    {
        var services = CreateServices(new Dictionary<string, string?>
        {
            ["Endatix:FeatureFlags:ExperimentalFeatures"] = "true"
        });

        await using var provider = services.BuildServiceProvider();
        var gate = provider.GetRequiredService<IFeatureGate>();

        var enabled = await gate.IsEnabledAsync(featureName!, TestContext.Current.CancellationToken);

        Assert.False(enabled);
    }

    [Fact]
    public async Task IsEnabledAsync_DeploymentFlagFalseOverAFilterInALowerLayer_IsOff()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Endatix:FeatureFlags:WhiteLabeling:EnabledFor:0:Name"] = "AlwaysOn" })
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Endatix:FeatureFlags:WhiteLabeling"] = "false" })
            .Build();
        await using var provider = CreateServices(configuration).BuildServiceProvider();
        var gate = provider.GetRequiredService<IFeatureGate>();

        // Act
        var enabled = await gate.IsEnabledAsync(FF.WhiteLabeling, TestContext.Current.CancellationToken);

        // Assert
        enabled.Should().BeFalse();
    }

    [Fact]
    public async Task IsEnabledAsync_DeploymentFlagFilterObjectOverTrue_IsOffAndWarnsOnce()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Endatix:FeatureFlags:WhiteLabeling"] = "true" })
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Endatix:FeatureFlags:WhiteLabeling:EnabledFor:0:Name"] = "AlwaysOn" })
            .Build();
        var logs = new RecordingLoggerProvider();
        await using var provider = CreateServices(configuration, logs).BuildServiceProvider();
        await using var firstRequest = provider.CreateAsyncScope();
        await using var secondRequest = provider.CreateAsyncScope();

        // Act
        var first = await firstRequest.ServiceProvider.GetRequiredService<IFeatureGate>()
            .IsEnabledAsync(FF.WhiteLabeling, TestContext.Current.CancellationToken);
        var second = await secondRequest.ServiceProvider.GetRequiredService<IFeatureGate>()
            .IsEnabledAsync(FF.WhiteLabeling, TestContext.Current.CancellationToken);

        // Assert
        first.Should().BeFalse();
        second.Should().BeFalse();
        logs.EventIds.Should().Equal(EndatixEventIds.Hosting.DeploymentFeatureFlagNotBoolean);
    }

    [Fact]
    public async Task IsEnabledAsync_DeploymentFlagNotSet_UsesTheCatalogueDefault()
    {
        // Arrange
        await using var provider = CreateServices([]).BuildServiceProvider();
        var gate = provider.GetRequiredService<IFeatureGate>();

        // Act
        var enabled = await gate.IsEnabledAsync(FF.ReportingModule, TestContext.Current.CancellationToken);

        // Assert
        enabled.Should().BeFalse();
    }

    [Fact]
    public async Task IsEnabledAsync_TenantFlagFilterObject_IsEvaluatedByFeatureManagementWithoutAWarning()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Endatix:FeatureFlags:ExperimentalFeatures:EnabledFor:0:Name"] = "AlwaysOn" })
            .Build();
        var logs = new RecordingLoggerProvider();
        await using var provider = CreateServices(configuration, logs).BuildServiceProvider();
        var gate = provider.GetRequiredService<IFeatureGate>();

        // Act
        var enabled = await gate.IsEnabledAsync(FF.ExperimentalFeatures, TestContext.Current.CancellationToken);

        // Assert
        enabled.Should().BeTrue();
        logs.EventIds.Should().NotContain(EndatixEventIds.Hosting.DeploymentFeatureFlagNotBoolean);
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        private readonly RecordingLogger _logger = new();

        public List<int> EventIds => _logger.EventIds;

        public ILogger CreateLogger(string categoryName) => _logger;

        public void Dispose()
        {
        }

        private sealed class RecordingLogger : ILogger
        {
            public List<int> EventIds { get; } = [];

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                EventIds.Add(eventId.Id);
        }
    }

    private sealed class TestTenantContext : ITenantContext
    {
        public long TenantId => 1;
    }

    private sealed class TestUserContext : IUserContext
    {
        public bool IsAnonymous => false;
        public bool IsAuthenticated => true;
        public string? GetCurrentUserId() => "test-user";
        public long? GetActorUserId() => null;
        public string? GetSessionStamp() => null;
        public User? GetCurrentUser() => new User(1, "test-user", "test@example.com", true);
    }
}