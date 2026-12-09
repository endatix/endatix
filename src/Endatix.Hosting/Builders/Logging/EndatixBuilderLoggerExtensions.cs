using Endatix.Framework.Logging;
using Microsoft.Extensions.Logging;

namespace Endatix.Hosting.Builders.Logging;

/// <summary>
/// Source-generated logging for Endatix host builder startup.
/// </summary>
internal static partial class EndatixBuilderLoggerExtensions
{
    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.BuilderInitializing,
        Level = LogLevel.Debug,
        Message = "Initializing EndatixBuilder")]
    public static partial void LogBuilderInitializing(this ILogger logger);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.BuilderInitialized,
        Level = LogLevel.Information,
        Message = "EndatixBuilder initialized successfully")]
    public static partial void LogBuilderInitialized(this ILogger logger);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.ConfigurationStarted,
        Level = LogLevel.Information,
        Message = "Starting Endatix configuration with default settings")]
    public static partial void LogConfigurationStarted(this ILogger logger);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.PersistenceConfigurationCompleted,
        Level = LogLevel.Information,
        Message = "Persistence configuration completed using {DbSystem}")]
    public static partial void LogPersistenceConfigurationCompleted(this ILogger logger, string dbSystem);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.InfrastructureConfigurationCompleted,
        Level = LogLevel.Information,
        Message = "Infrastructure configuration completed")]
    public static partial void LogInfrastructureConfigurationCompleted(this ILogger logger);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.ApiConfigurationCompleted,
        Level = LogLevel.Information,
        Message = "API configuration completed")]
    public static partial void LogApiConfigurationCompleted(this ILogger logger);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.HealthChecksConfigurationCompleted,
        Level = LogLevel.Information,
        Message = "Health checks configuration completed")]
    public static partial void LogHealthChecksConfigurationCompleted(this ILogger logger);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.ConfigurationCompleted,
        Level = LogLevel.Information,
        Message = "Endatix configuration completed successfully")]
    public static partial void LogConfigurationCompleted(this ILogger logger);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.MinimalSetupCompleted,
        Level = LogLevel.Information,
        Message = "Minimal setup completed with {DbSystem} persistence")]
    public static partial void LogMinimalSetupCompleted(this ILogger logger, string dbSystem);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.ModuleSkippedFeatureFlag,
        Level = LogLevel.Debug,
        Message = "Skipped module {AssemblyName}: feature flag {FeatureFlag} is disabled")]
    public static partial void LogModuleSkippedFeatureFlag(
        this ILogger logger,
        string assemblyName,
        string? featureFlag);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.DeploymentFeatureFlagNotBoolean,
        Level = LogLevel.Warning,
        Message = "Skipped module {AssemblyName}: feature flag {FeatureFlag} is set to a value other than true or false, which counts as off")]
    public static partial void LogModuleFeatureFlagNotBoolean(
        this ILogger logger,
        string assemblyName,
        string featureFlag);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.ModuleSkippedAlreadyRegistered,
        Level = LogLevel.Debug,
        Message = "Skipped module {AssemblyName}: already registered")]
    public static partial void LogModuleSkippedAlreadyRegistered(this ILogger logger, string assemblyName);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.ModuleRegistered,
        Level = LogLevel.Debug,
        Message = "Registered module from assembly {AssemblyName}")]
    public static partial void LogModuleRegistered(this ILogger logger, string assemblyName);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.ModuleEndpointsNotDiscovered,
        Level = LogLevel.Warning,
        Message = "Module {AssemblyName} declares FastEndpoints endpoints but does not implement IHasFastEndpoints, so they will not be discovered")]
    public static partial void LogModuleEndpointsNotDiscovered(this ILogger logger, string assemblyName);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.FinalizingConfiguration,
        Level = LogLevel.Debug,
        Message = "Finalizing all configurations")]
    public static partial void LogFinalizingConfiguration(this ILogger logger);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.MigrationContributorMissing,
        Level = LogLevel.Warning,
        Message = "Module {AssemblyName} implements IHasDbMigrations but did not register a migration contributor via AddDbContextWithMigrations")]
    public static partial void LogMigrationContributorMissing(this ILogger logger, string assemblyName);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.ConfigurationFinalized,
        Level = LogLevel.Information,
        Message = "All configurations have been finalized")]
    public static partial void LogConfigurationFinalized(this ILogger logger);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.DataOptionFromDefault,
        Level = LogLevel.Debug,
        Message = "Setting {SettingName}={SettingValue} from code default")]
    public static partial void LogDataOptionFromDefault(
        this ILogger logger,
        string settingName,
        string settingValue);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.DataOptionFromConfiguration,
        Level = LogLevel.Debug,
        Message = "Using {SettingName}={SettingValue} value from configuration")]
    public static partial void LogDataOptionFromConfiguration(
        this ILogger logger,
        string settingName,
        string settingValue);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.PersistenceSetupMessage,
        Level = LogLevel.Debug,
        Message = "[Persistence Setup] {Message}")]
    public static partial void LogPersistenceSetup(this ILogger logger, string message);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.SnowflakeWorkerIdConfigurationWins,
        Level = LogLevel.Warning,
        Message = "Endatix:Data:SnowflakeWorkerId is {ConfiguredValue} in configuration and {BuilderValue} on the builder; configuration wins")]
    public static partial void LogSnowflakeWorkerIdConfigurationWins(
        this ILogger logger,
        string configuredValue,
        int builderValue);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.SwaggerMiddlewareAdded,
        Level = LogLevel.Information,
        Message = "Adding the API docs through UseSwagger")]
    public static partial void LogSwaggerMiddlewareAdded(this ILogger logger);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.HealthChecksMiddlewareAdded,
        Level = LogLevel.Information,
        Message = "Adding health checks middleware with path: {Path}")]
    public static partial void LogHealthChecksMiddlewareAdded(this ILogger logger, string path);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.TelemetryConfigured,
        Level = LogLevel.Information,
        Message = "OpenTelemetry configured: exporting to {OtlpEndpoint} with {Instrumentation} instrumentation")]
    public static partial void LogTelemetryConfigured(
        this ILogger logger,
        string otlpEndpoint,
        string instrumentation);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.TelemetrySkippedNoExporter,
        Level = LogLevel.Debug,
        Message = "OpenTelemetry not configured: no OTLP endpoint set, so no exporter was registered")]
    public static partial void LogTelemetrySkippedNoExporter(this ILogger logger);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.LoggingConfigured,
        Level = LogLevel.Debug,
        Message = "Logging configured: providers cleared, console registered")]
    public static partial void LogLoggingConfigured(this ILogger logger);

    [LoggerMessage(
        EventId = EndatixEventIds.Hosting.LegacySerilogSectionDetected,
        Level = LogLevel.Warning,
        Message = "A '{LegacySection}' configuration section is present but is no longer read. Endatix "
                + "now configures logging through '{CurrentSection}'; the levels and sinks in "
                + "'{LegacySection}' have no effect. Move the minimum levels to "
                + "'{CurrentSection}:LogLevel'. Configuration reference: {DocsUrl}")]
    public static partial void LogLegacySerilogSectionDetected(
        this ILogger logger,
        string legacySection,
        string currentSection,
        string docsUrl);
}
