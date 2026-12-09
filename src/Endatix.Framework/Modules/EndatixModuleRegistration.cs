using Endatix.Framework.Configuration;
using Endatix.Framework.FeatureFlags;
using Microsoft.Extensions.Configuration;

namespace Endatix.Framework.Modules;

/// <summary>
/// Host-configuration helpers for <see cref="IEndatixModule"/> registration.
/// </summary>
public static class EndatixModuleRegistration
{
    /// <summary>
    /// Returns whether the module should be registered given current host configuration.
    /// </summary>
    public static bool ShouldRegister(IConfiguration configuration, IEndatixModule module)
    {
        if (module is not IHasFeatureFlag featureFlagModule)
        {
            return true;
        }

        return IsFeatureFlagEnabled(configuration, featureFlagModule.FeatureFlag);
    }

    /// <summary>
    /// Returns whether the named feature flag is enabled in <c>Endatix:FeatureFlags</c>. Only an absent setting
    /// takes the flag's <see cref="FeatureFlagCatalogue"/> default. Anything other than <c>true</c> or
    /// <c>false</c> is off: an empty or null value, another word, or a filter object, which startup has no tenant or
    /// user to evaluate against.
    /// </summary>
    public static bool IsFeatureFlagEnabled(IConfiguration configuration, string featureName)
    {
        if (string.IsNullOrWhiteSpace(featureName))
        {
            return false;
        }

        if (IsAbsent(configuration, featureName))
        {
            return FeatureFlagCatalogue.FindByConfigKey(featureName)?.DefaultValue is true;
        }

        return bool.TryParse(FeatureFlagsSection(configuration)[featureName], out var enabled) && enabled;
    }

    /// <summary>
    /// Returns whether the named feature flag is set, but to something other than <c>true</c> or <c>false</c>,
    /// which <see cref="IsFeatureFlagEnabled"/> reads as off.
    /// </summary>
    public static bool HasNonBooleanSetting(IConfiguration configuration, string featureName)
    {
        if (string.IsNullOrWhiteSpace(featureName))
        {
            return false;
        }

        return !IsAbsent(configuration, featureName)
            && !bool.TryParse(FeatureFlagsSection(configuration)[featureName], out _);
    }

    private static IConfigurationSection FeatureFlagsSection(IConfiguration configuration) =>
        configuration.GetSection($"{EndatixOptionsBase.RootSectionName}:{FeatureFlagsOptions.RelativeSectionPath}");

    // A key with a null value (JSON null) has no value and no children, yet it is set; only the parent's
    // key list tells it apart from a key that is not there.
    private static bool IsAbsent(IConfiguration configuration, string featureName) =>
        !FeatureFlagsSection(configuration)
            .GetChildren()
            .Any(child => string.Equals(child.Key, featureName, StringComparison.OrdinalIgnoreCase));
}
