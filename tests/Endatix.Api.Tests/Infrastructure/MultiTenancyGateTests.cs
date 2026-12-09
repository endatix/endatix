using Endatix.Api.Infrastructure;
using Endatix.Framework.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Endatix.Api.Tests.Infrastructure;

public sealed class MultiTenancyGateTests
{
    [Fact]
    public void IsEnabled_FilterObjectOverTrueInALowerLayer_IsOffAndWarnsOnce()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Endatix:FeatureFlags:MultiTenancy"] = "true" })
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Endatix:FeatureFlags:MultiTenancy:EnabledFor:0:Name"] = "AlwaysOn" })
            .Build();
        var logger = new RecordingLogger();

        // Act
        var first = MultiTenancyGate.IsEnabled(configuration, logger);
        var second = MultiTenancyGate.IsEnabled(configuration, logger);

        // Assert
        first.Should().BeFalse();
        second.Should().BeFalse();
        logger.Entries.Should().Equal((LogLevel.Warning, EndatixEventIds.Hosting.DeploymentFeatureFlagNotBoolean));
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, int EventId)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, eventId.Id));
    }
}
