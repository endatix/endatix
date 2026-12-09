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
}
