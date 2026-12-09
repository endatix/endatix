using Endatix.Framework.Modules;
using Microsoft.Extensions.Configuration;

namespace Endatix.Framework.Tests.FeatureFlags;

public class ModuleFlagDefaultsTests
{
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

    [Theory]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData("TRUE", true)]
    [InlineData("garbage", true)]
    public void IsFeatureFlagEnabled_JobsModuleValue_ParsesOrFallsBackToTheDefault(string value, bool expected)
    {
        // Arrange
        var configuration = WithSettings(new() { ["Endatix:FeatureFlags:JobsModule"] = value });

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "JobsModule");

        // Assert
        enabled.Should().Be(expected);
    }

    [Fact]
    public void IsFeatureFlagEnabled_DefaultOffFlagWithUnreadableValue_StaysOff()
    {
        // Arrange
        var configuration = WithSettings(new() { ["Endatix:FeatureFlags:ReportingModule"] = "yes" });

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "ReportingModule");

        // Assert
        enabled.Should().BeFalse();
    }

    [Fact]
    public void IsFeatureFlagEnabled_JobsModuleFilterObject_IsOff()
    {
        // Arrange
        var configuration = WithSettings(new()
        {
            ["Endatix:FeatureFlags:JobsModule:EnabledFor:0:Name"] = "Percentage",
        });

        // Act
        var enabled = EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, "JobsModule");

        // Assert
        enabled.Should().BeFalse();
    }

    private static IConfiguration WithSettings(Dictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
}
