using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Endatix.Framework.Configuration;
using Endatix.Framework.FeatureFlags;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Endatix.Framework.Modules;

/// <summary>
/// Host-configuration helpers for <see cref="IEndatixModule"/> registration.
/// </summary>
public static class EndatixModuleRegistration
{
    // Keyed by logger: a host's logger factory hands out one logger per category, so a flag read on every request
    // warns once per category, and separate hosts in one process each warn.
    private static readonly ConditionalWeakTable<ILogger, ConcurrentDictionary<string, byte>> WarnedFlags = new();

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

        return IsOn(ReadSetting(configuration, featureName), featureName);
    }

    /// <summary>
    /// Reads the flag as <see cref="IsFeatureFlagEnabled(IConfiguration, string)"/> does, and logs a warning to
    /// <paramref name="logger"/> the first time that a value other than <c>true</c> or <c>false</c> turns it off.
    /// </summary>
    /// <remarks>
    /// The value is not cached, so a reloaded configuration takes effect on the next read.
    /// </remarks>
    public static bool IsFeatureFlagEnabled(IConfiguration configuration, string featureName, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(featureName))
        {
            return false;
        }

        var setting = ReadSetting(configuration, featureName);
        if (setting == FlagSetting.NotBoolean && FirstWarning(logger, featureName))
        {
            logger.LogFeatureFlagNotBoolean(featureName);
        }

        return IsOn(setting, featureName);
    }

    /// <summary>
    /// Returns whether the named feature flag is set, but to something other than <c>true</c> or <c>false</c>,
    /// which <see cref="IsFeatureFlagEnabled(IConfiguration, string)"/> reads as off.
    /// </summary>
    public static bool HasNonBooleanSetting(IConfiguration configuration, string featureName) =>
        !string.IsNullOrWhiteSpace(featureName)
        && ReadSetting(configuration, featureName) == FlagSetting.NotBoolean;

    private enum FlagSetting
    {
        Absent,
        True,
        False,
        NotBoolean,
    }

    private static bool FirstWarning(ILogger logger, string featureName) =>
        WarnedFlags.GetValue(logger, _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase))
            .TryAdd(featureName, 0);

    private static bool IsOn(FlagSetting setting, string featureName) => setting switch
    {
        FlagSetting.Absent => FeatureFlagCatalogue.FindByConfigKey(featureName)?.DefaultValue is true,
        FlagSetting.True => true,
        _ => false,
    };

    private static FlagSetting ReadSetting(IConfiguration configuration, string featureName) =>
        configuration is IConfigurationRoot root
            ? ReadTopLayer(root, featureName)
            : ReadMerged(configuration, featureName);

    // The highest-priority provider that sets the flag decides, whether it holds a value or an object. The merged
    // view cannot tell: it mixes one layer's value with another layer's child keys.
    private static FlagSetting ReadTopLayer(IConfigurationRoot root, string featureName)
    {
        var flagsPath = FlagsPath();
        var key = ConfigurationPath.Combine(flagsPath, featureName);
        var provider = Layers(root).LastOrDefault(candidate => IsListed(candidate, flagsPath, featureName));
        if (provider is null)
        {
            return FlagSetting.Absent;
        }

        provider.TryGet(key, out var value);
        return Classify(provider.GetChildKeys([], key).Any(), value);
    }

    // A chained configuration answers from the merged view of its own layers, so its layers are read one by one.
    private static IEnumerable<IConfigurationProvider> Layers(IConfigurationRoot root) =>
        root.Providers.SelectMany(provider => provider is ChainedConfigurationProvider { Configuration: IConfigurationRoot inner }
            ? Layers(inner)
            : [provider]);

    private static FlagSetting ReadMerged(IConfiguration configuration, string featureName)
    {
        var flags = configuration.GetSection(FlagsPath());
        if (!flags.GetChildren().Any(child => IsSameKey(child.Key, featureName)))
        {
            return FlagSetting.Absent;
        }

        var setting = flags.GetSection(featureName);
        return Classify(setting.GetChildren().Any(), setting.Value);
    }

    // The provider's key list, not TryGet, so that a key set to null (JSON null) counts as set.
    private static bool IsListed(IConfigurationProvider provider, string flagsPath, string featureName) =>
        provider.GetChildKeys([], flagsPath).Any(key => IsSameKey(key, featureName));

    private static FlagSetting Classify(bool hasChildren, string? value)
    {
        if (hasChildren || !bool.TryParse(value, out var enabled))
        {
            return FlagSetting.NotBoolean;
        }

        return enabled ? FlagSetting.True : FlagSetting.False;
    }

    private static string FlagsPath() =>
        ConfigurationPath.Combine(EndatixOptionsBase.RootSectionName, FeatureFlagsOptions.RelativeSectionPath);

    private static bool IsSameKey(string key, string featureName) =>
        string.Equals(key, featureName, StringComparison.OrdinalIgnoreCase);
}
