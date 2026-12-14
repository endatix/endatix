using Endatix.Framework.Logging;
using Endatix.Framework.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Endatix.Framework.Tests.FeatureFlags;

public class ModuleFlagDefaultsTests
{
    private const string JobsModuleKey = "Endatix:FeatureFlags:JobsModule";

    [Theory]
    [InlineData("JobsModule", true)]
    [InlineData("ReportingModule", false)]
    [InlineData("CustomModule", false)]
    public void IsFeatureFlagEnabled_MissingSetting_UsesTheDeclaredDefault(string flag, bool expected)
    {
        // Arrange
        var configuration = new ConfigurationBuilder().Build();

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, flag);

        // Assert
        enabled.Should().Be(expected);
    }

    [Fact]
    public void IsFeatureFlagEnabled_MissingSettingNamedInOtherCase_UsesTheDeclaredDefault()
    {
        // Arrange
        var configuration = new ConfigurationBuilder().Build();

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "jobsmodule");

        // Assert
        enabled.Should().BeTrue();
    }

    [Fact]
    public void IsFeatureFlagEnabled_FilterObjectOverABooleanInALowerLayer_IsOff()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [JobsModuleKey] = "true" })
            .AddInMemoryCollection(new Dictionary<string, string?> { [$"{JobsModuleKey}:EnabledFor:0:Name"] = "AlwaysOn" })
            .Build();

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "JobsModule");
        var nonBoolean = EndatixModuleRegistration.HasNonBooleanSetting(configuration, "JobsModule");

        // Assert
        enabled.Should().BeFalse();
        nonBoolean.Should().BeTrue();
    }

    [Fact]
    public void IsFeatureFlagEnabled_BooleanOverAFilterObjectInALowerLayer_UsesTheBoolean()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [$"{JobsModuleKey}:EnabledFor:0:Name"] = "AlwaysOn" })
            .AddInMemoryCollection(new Dictionary<string, string?> { [JobsModuleKey] = "false" })
            .Build();

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "JobsModule");
        var nonBoolean = EndatixModuleRegistration.HasNonBooleanSetting(configuration, "JobsModule");

        // Assert
        enabled.Should().BeFalse();
        nonBoolean.Should().BeFalse();
    }

    [Fact]
    public void IsFeatureFlagEnabled_TrueOverAFilterObjectInALowerLayer_IsOn()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [$"{JobsModuleKey}:EnabledFor:0:Name"] = "AlwaysOn" })
            .AddInMemoryCollection(new Dictionary<string, string?> { [JobsModuleKey] = "true" })
            .Build();

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "JobsModule");

        // Assert
        enabled.Should().BeTrue();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("false", false)]
    [InlineData("yes", false)]
    public void IsFeatureFlagEnabled_ConfigurationThatIsNotARoot_ReadsTheMergedView(string? value, bool expected)
    {
        // Arrange
        var root = value is null ? WithSettings([]) : WithSettings(new() { [JobsModuleKey] = value });
        var configuration = new NotARoot(root);

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "JobsModule");

        // Assert
        enabled.Should().Be(expected);
    }

    [Fact]
    public void IsFeatureFlagEnabled_LayersInsideAChainedConfiguration_HighestLayerDecides()
    {
        // Arrange
        var inner = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [$"{JobsModuleKey}:EnabledFor:0:Name"] = "AlwaysOn" })
            .AddInMemoryCollection(new Dictionary<string, string?> { [JobsModuleKey] = "true" })
            .Build();
        var configuration = new ConfigurationBuilder().AddConfiguration(inner).Build();

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "JobsModule");
        var nonBoolean = EndatixModuleRegistration.HasNonBooleanSetting(configuration, "JobsModule");

        // Assert
        enabled.Should().BeTrue();
        nonBoolean.Should().BeFalse();
    }

    public static TheoryData<string, string?> NotBooleanSettings => new()
    {
        { "", null },
        { ":EnabledFor:0:Name", "AlwaysOn" },
    };

    [Theory]
    [MemberData(nameof(NotBooleanSettings))]
    public void HasNonBooleanSetting_ConfigurationThatIsNotARoot_IsTrueAndTheFlagIsOff(string keySuffix, string? value)
    {
        // Arrange
        var configuration = new NotARoot(WithSettings(new() { [JobsModuleKey + keySuffix] = value }));

        // Act
        var nonBoolean = EndatixModuleRegistration.HasNonBooleanSetting(configuration, "JobsModule");
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "JobsModule");

        // Assert
        nonBoolean.Should().BeTrue();
        enabled.Should().BeFalse();
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData("TRUE", true)]
    [InlineData(" true ", true)]
    public void IsFeatureFlagEnabled_JobsModuleBoolean_UsesTheValue(string value, bool expected)
    {
        // Arrange
        var configuration = WithSettings(new() { [JobsModuleKey] = value });

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "JobsModule");

        // Assert
        enabled.Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("yes")]
    [InlineData("1")]
    public void IsFeatureFlagEnabled_JobsModuleNotBoolean_IsOff(string value)
    {
        // Arrange
        var configuration = WithSettings(new() { [JobsModuleKey] = value });

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "JobsModule");

        // Assert
        enabled.Should().BeFalse();
    }

    [Fact]
    public void IsFeatureFlagEnabled_JobsModuleNull_IsOff()
    {
        // Arrange
        var configuration = WithSettings(new() { [JobsModuleKey] = null });

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "JobsModule");

        // Assert
        enabled.Should().BeFalse();
    }

    [Fact]
    public void IsFeatureFlagEnabled_JobsModuleKeyInOtherCase_UsesTheValue()
    {
        // Arrange
        var configuration = WithSettings(new() { ["Endatix:FeatureFlags:jobsmodule"] = "false" });

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "JobsModule");

        // Assert
        enabled.Should().BeFalse();
    }

    [Fact]
    public void IsFeatureFlagEnabled_JobsModuleFilterObject_IsOff()
    {
        // Arrange
        var configuration = WithSettings(new() { [$"{JobsModuleKey}:EnabledFor:0:Name"] = "Percentage" });

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "JobsModule");

        // Assert
        enabled.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("yes")]
    public void HasNonBooleanSetting_NotBooleanValue_IsTrue(string value)
    {
        // Arrange
        var configuration = WithSettings(new() { [JobsModuleKey] = value });

        // Act
        var nonBoolean = EndatixModuleRegistration.HasNonBooleanSetting(configuration, "JobsModule");

        // Assert
        nonBoolean.Should().BeTrue();
    }

    [Fact]
    public void HasNonBooleanSetting_NullValue_IsTrue()
    {
        // Arrange
        var configuration = WithSettings(new() { [JobsModuleKey] = null });

        // Act
        var nonBoolean = EndatixModuleRegistration.HasNonBooleanSetting(configuration, "JobsModule");

        // Assert
        nonBoolean.Should().BeTrue();
    }

    [Fact]
    public void HasNonBooleanSetting_FilterObject_IsTrue()
    {
        // Arrange
        var configuration = WithSettings(new() { [$"{JobsModuleKey}:EnabledFor:0:Name"] = "Percentage" });

        // Act
        var nonBoolean = EndatixModuleRegistration.HasNonBooleanSetting(configuration, "JobsModule");

        // Assert
        nonBoolean.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("true")]
    public void HasNonBooleanSetting_AbsentOrBoolean_IsFalse(string? value)
    {
        // Arrange
        var configuration = WithSettings(value is null ? [] : new() { [JobsModuleKey] = value });

        // Act
        var nonBoolean = EndatixModuleRegistration.HasNonBooleanSetting(configuration, "JobsModule");

        // Assert
        nonBoolean.Should().BeFalse();
    }

    [Fact]
    public void IsFeatureFlagEnabled_DefaultOffFlagWithFilterObjectOverTrueInALowerLayer_IsOffAndWarns()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Endatix:FeatureFlags:ReportingModule"] = "true" })
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Endatix:FeatureFlags:ReportingModule:EnabledFor:0:Name"] = "AlwaysOn" })
            .Build();
        var logger = new RecordingLogger();

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "ReportingModule", logger);

        // Assert
        enabled.Should().BeFalse();
        logger.Entries.Should().Equal((LogLevel.Warning, EndatixEventIds.Hosting.DeploymentFeatureFlagNotBoolean));
    }

    [Fact]
    public void IsFeatureFlagEnabled_NotBooleanReadTwice_WarnsOnce()
    {
        // Arrange
        var flag = $"WarnOnce{Guid.NewGuid():N}";
        var configuration = WithSettings(new() { [$"Endatix:FeatureFlags:{flag}"] = "yes" });
        var logger = new RecordingLogger();
        EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, flag, logger);

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, flag, logger);

        // Assert
        enabled.Should().BeFalse();
        logger.Entries.Should().ContainSingle();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void IsFeatureFlagEnabled_AbsentOrBooleanWithALogger_UsesTheValueWithoutAWarning(string? value, bool expected)
    {
        // Arrange
        var flag = $"NoWarning{Guid.NewGuid():N}";
        var configuration = WithSettings(value is null ? [] : new() { [$"Endatix:FeatureFlags:{flag}"] = value });
        var logger = new RecordingLogger();

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, flag, logger);

        // Assert
        enabled.Should().Be(expected);
        logger.Entries.Should().BeEmpty();
    }

    private static IConfiguration WithSettings(Dictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, int EventId)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, eventId.Id));
    }

    private sealed class NotARoot(IConfiguration inner) : IConfiguration
    {
        public string? this[string key]
        {
            get => inner[key];
            set => inner[key] = value;
        }

        public IEnumerable<IConfigurationSection> GetChildren() => inner.GetChildren();

        public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() => inner.GetReloadToken();

        public IConfigurationSection GetSection(string key) => inner.GetSection(key);
    }
}
