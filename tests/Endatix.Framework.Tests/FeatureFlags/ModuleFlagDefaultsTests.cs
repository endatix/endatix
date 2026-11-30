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
        var configuration = new ConfigurationBuilder().Build();

        EndatixModuleRegistration.IsFeatureFlagEnabled(configuration, flag).Should().Be(expected);
    }
}
