namespace Endatix.Framework.FeatureFlags;

/// <summary>
/// Feature flag keys for the Feature Flags system.
/// </summary>
/// <remarks>
/// These values double as the configuration paths under <c>Endatix:FeatureFlags</c> — both
/// <see cref="Modules.EndatixModuleRegistration.IsFeatureFlagEnabled(Microsoft.Extensions.Configuration.IConfiguration, string)"/> and Microsoft.FeatureManagement
/// resolve a flag by looking its name up in that section. They are therefore the
/// <see cref="FeatureFlagDefinition.ConfigKey"/> of each entry in <see cref="FeatureFlagCatalogue"/>,
/// and must not be changed: an install setting <c>Endatix:FeatureFlags:ReportingModule</c> would
/// silently fall back to the default. The kebab-case evaluator keys live in the catalogue instead, and
/// these constants adopt them only once nothing resolves configuration by flag name.
/// <para>
/// When the flag is not set, <see cref="Modules.EndatixModuleRegistration"/> takes the catalogue default, while
/// Microsoft.FeatureManagement reports it off. An empty or other non-boolean value is off for both; a
/// filter object is off for <see cref="Modules.EndatixModuleRegistration"/>, while Microsoft.FeatureManagement
/// evaluates it.
/// </para>
/// </remarks>
public static class FeatureFlags
{

    /// <summary>
    /// Feature flag key for enabling Experimental Features.
    /// </summary>
    public const string ExperimentalFeatures = "ExperimentalFeatures";

    /// <summary>
    /// Feature flag key for enabling Advanced Analytics.
    /// </summary>
    public const string AdvancedAnalytics = "AdvancedAnalytics";

    /// <summary>
    /// Feature flag key for enabling Form Analytics.
    /// </summary>
    public const string FormAnalytics = "FormAnalytics";

    /// <summary>
    /// Feature flag key for enabling Storage Stats.
    /// </summary>
    public const string StorageStats = "StorageStats";

    /// <summary>
    /// Feature flag key for enabling Data Lists.
    /// </summary>
    public const string DataLists = "DataLists";

    /// <summary>
    /// Feature flag key for enabling the Reporting module (endpoints, DbContext, migrations).
    /// </summary>
    public const string ReportingModule = "ReportingModule";

    /// <summary>
    /// Feature flag key for enabling the Background Jobs module (queue persistence, migrations).
    /// </summary>
    public const string JobsModule = "JobsModule";

    /// <summary>
    /// Feature flag key for enabling the Audience module (directory, later import and links).
    /// </summary>
    public const string PersonalizationModule = "PersonalizationModule";

    /// <summary>
    /// Feature flag key for enabling multi-tenancy management (create/edit tenants, assume, switch, self-reg).
    /// Deployment-scoped: PlatformAdmin flows run without a target-tenant evaluation context.
    /// </summary>
    public const string MultiTenancy = "MultiTenancy";

    /// <summary>
    /// Feature flag key for white-labeling: with it off, a mounted brand pack is ignored and the built-in brand
    /// applies. Deployment-scoped, read once at startup. The Hub's <c>white-labeling</c> flag is set from the same
    /// Helm value (<c>whiteLabeling.enabled</c>).
    /// </summary>
    public const string WhiteLabeling = "WhiteLabeling";
}
