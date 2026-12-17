using System.Reflection;
using Ardalis.GuardClauses;
using Endatix.Api.Infrastructure;
using Endatix.Framework.Hosting;
using Endatix.Framework.Modules;
using Endatix.Hosting.Builders.Logging;
using Endatix.Infrastructure.Identity;
using Endatix.Modules.Audience;
using Endatix.Modules.Jobs;
using Endatix.Modules.Jobs.Api;
using Endatix.Modules.Reporting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Hosting.Builders;

/// <summary>
/// Root builder for configuring Endatix services using a fluent builder pattern.
/// Provides specialized builders for API, persistence, infrastructure,
/// logging, and health monitoring components.
/// </summary>
/// <example>
/// // Basic usage
/// builder.Host.ConfigureEndatix();
/// 
/// // Custom configuration
/// builder.Host.ConfigureEndatix(endatix => endatix
///     .UseSqlServer&lt;AppDbContext&gt;()
///     .Api.AddSwagger().Build());
/// </example>
public class EndatixBuilder : IBuilderRoot
{
    private readonly List<IEndatixModule> _modules = [];
    private Func<IEndatixModule, bool> _keepsSchemaOf = _ => true;
    private readonly EndatixLoggingBuilder? _loggingBuilder;
    private readonly ILogger<EndatixBuilder> _logger;

    /// <summary>The modules <see cref="UseModule"/> accepted, in registration order.</summary>
    internal IReadOnlyList<IEndatixModule> Modules => _modules;

    /// <summary>
    /// Gets the service collection.
    /// </summary>
    public IServiceCollection Services { get; }

    /// <summary>
    /// Gets the configuration.
    /// </summary>
    public IConfiguration Configuration { get; }

    /// <summary>
    /// Gets the application environment.
    /// </summary>
    public IAppEnvironment? AppEnvironment { get; }

    /// <summary>
    /// Builder for API configuration (routing, versioning, documentation).
    /// </summary>
    public EndatixApiBuilder Api { get; }

    /// <summary>
    /// Builder for database configuration (contexts, migrations, data access).
    /// </summary>
    public EndatixPersistenceBuilder Persistence { get; }

    /// <summary>
    /// Builder for logging configuration.
    /// </summary>
    public EndatixLoggingBuilder Logging => _loggingBuilder!;

    /// <summary>
    /// Logger factory for creating category-specific loggers.
    /// </summary>
    public ILoggerFactory LoggerFactory { get; private set; }

    /// <summary>
    /// Builder for infrastructure services (data access, identity, messaging, integrations).
    /// </summary>
    /// <example>
    /// endatix.Infrastructure.Messaging.Configure(options => {
    ///     options.IncludeLoggingPipeline = true;
    /// });
    /// </example>
    public EndatixInfrastructureBuilder Infrastructure { get; }

    /// <summary>
    /// Builder for health monitoring configuration.
    /// </summary>
    public EndatixHealthChecksBuilder HealthChecks { get; }

    /// <summary>
    /// Builder for OpenTelemetry metrics and traces.
    /// </summary>
    /// <example>
    /// endatix.Telemetry.UseDefaults().DisableInstrumentation(Instrumentations.Runtime).Build();
    /// </example>
    public EndatixTelemetryBuilder Telemetry { get; }

    /// <summary>
    /// Initializes a new instance of the EndatixBuilder class.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration.</param>
    public EndatixBuilder(
        IServiceCollection services,
        IConfiguration configuration)
        : this(services, configuration, startupLoggerFactory: null)
    {
    }

    /// <summary>
    /// Initializes a new instance whose builder diagnostics go to <paramref name="startupLoggerFactory"/>
    /// instead of the startup console logger.
    /// </summary>
    internal EndatixBuilder(
        IServiceCollection services,
        IConfiguration configuration,
        ILoggerFactory? startupLoggerFactory)
    {
        Services = services;
        Configuration = configuration;

        // Create and initialize the logging builder
        _loggingBuilder = new EndatixLoggingBuilder(services, configuration);
        LoggerFactory = startupLoggerFactory ?? _loggingBuilder.GetComponents();
        _logger = LoggerFactory.CreateLogger<EndatixBuilder>();

        _logger.LogBuilderInitializing();

        // Try to get IAppEnvironment from DI
        var serviceProvider = services.BuildServiceProvider();
        AppEnvironment = serviceProvider.GetService<IAppEnvironment>();

        // Initialize builders
        Infrastructure = new EndatixInfrastructureBuilder(this);
        Api = new EndatixApiBuilder(this);
        Persistence = new EndatixPersistenceBuilder(this);
        HealthChecks = new EndatixHealthChecksBuilder(this);
        Telemetry = new EndatixTelemetryBuilder(this);

        _logger.LogBuilderInitialized();
    }

    /// <summary>
    /// Configures all Endatix components with recommended defaults.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public EndatixBuilder UseDefaults()
    {
        // Set up logging with defaults first
        Logging.UseDefaults();

        _logger.LogConfigurationStarted();

        var databaseProvider = GetConfiguredDatabaseProvider();
        Persistence.UseDefaults(databaseProvider);
        _logger.LogPersistenceConfigurationCompleted(databaseProvider.ToString());

        Infrastructure.UseDefaults();
        _logger.LogInfrastructureConfigurationCompleted();

        Api.UseDefaults();
        _logger.LogApiConfigurationCompleted();

        // Configure health checks with default settings
        HealthChecks.UseDefaults();
        _logger.LogHealthChecksConfigurationCompleted();

        // Telemetry only records intent here; nothing is registered until FinalizeConfiguration()
        // calls Telemetry.Build(), so it stays a no-op unless an OTLP endpoint is configured.
        Telemetry.UseDefaults();

        // UseModule honours the module's feature flag, and wires its endpoints and FastEndpoints
        // configuration (Reporting serializers and endpoint metadata) via IHasFastEndpoints only
        // when the module actually registers.
        UseModule(JobsModule.Instance);
        UseModule(JobsApiModule.Instance);
        UseModule(AudienceModule.Instance);
        UseModule(ReportingModule.Instance);

        _logger.LogConfigurationCompleted();
        return this;
    }

    /// <summary>
    /// Gets the configured database provider from configuration or defaults to SQL Server.
    /// </summary>
    internal DatabaseProvider GetConfiguredDatabaseProvider()
    {
        var providerName = Configuration.GetConnectionString("DefaultConnection_DbProvider")?.ToLowerInvariant();

        if (!string.IsNullOrEmpty(providerName) &&
            Enum.TryParse<DatabaseProvider>(providerName, true, out var provider))
        {
            return provider;
        }

        return DatabaseProvider.SqlServer;
    }

    /// <summary>
    /// Configures Endatix with minimal essential settings.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public EndatixBuilder UseMinimalSetup()
    {
        // Configure only essential services
        var databaseProvider = GetConfiguredDatabaseProvider();
        Persistence.UseDefaults(databaseProvider);
        _logger.LogMinimalSetupCompleted(databaseProvider.ToString());

        return this;
    }

    #region Persistence Convenience Methods

    /// <summary>
    /// Configures SQL Server persistence with default settings.
    /// Also configures identity context if different from TContext.
    /// </summary>
    /// <typeparam name="TContext">The database context type.</typeparam>
    /// <returns>The builder for chaining.</returns>
    public EndatixBuilder UseSqlServer<TContext>() where TContext : DbContext
    {
        Persistence.UseSqlServer<TContext>();

        // Also register the identity context if not already registered
        if (typeof(TContext) != typeof(AppIdentityDbContext))
        {
            Persistence.UseSqlServer<AppIdentityDbContext>();
        }

        return this;
    }

    /// <summary>
    /// Configures SQL Server persistence with custom options.
    /// </summary>
    /// <typeparam name="TContext">The database context type.</typeparam>
    /// <param name="configAction">Action to configure SQL Server options.</param>
    /// <returns>The builder for chaining.</returns>
    /// <example>
    /// .UseSqlServer&lt;AppDbContext&gt;(options => {
    ///     options.WithConnectionString("Server=myServer;Database=myDb;Trusted_Connection=True;");
    /// })
    /// </example>
    public EndatixBuilder UseSqlServer<TContext>(Action<object> configAction) where TContext : DbContext
    {
        Persistence.UseSqlServer<TContext>(configAction);
        return this;
    }

    /// <summary>
    /// Configures PostgreSQL persistence with default settings.
    /// Also configures identity context if different from TContext.
    /// </summary>
    /// <typeparam name="TContext">The database context type.</typeparam>
    /// <returns>The builder for chaining.</returns>
    public EndatixBuilder UsePostgreSql<TContext>() where TContext : DbContext
    {
        Persistence.UsePostgreSql<TContext>();

        // Also register the identity context if not already registered
        if (typeof(TContext) != typeof(AppIdentityDbContext))
        {
            Persistence.UsePostgreSql<AppIdentityDbContext>();
        }

        return this;
    }

    /// <summary>
    /// Configures PostgreSQL persistence with custom options.
    /// </summary>
    /// <typeparam name="TContext">The database context type.</typeparam>
    /// <param name="configAction">Action to configure PostgreSQL options.</param>
    /// <returns>The builder for chaining.</returns>
    /// <example>
    /// .UsePostgreSql&lt;AppDbContext&gt;(options => {
    ///     options.WithConnectionString("Host=localhost;Database=mydb;Username=postgres;Password=password");
    /// })
    /// </example>
    public EndatixBuilder UsePostgreSql<TContext>(Action<object> configAction) where TContext : DbContext
    {
        Persistence.UsePostgreSql<TContext>(configAction);
        return this;
    }

    /// <summary>
    /// Enables automatic database migrations at application startup.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public EndatixBuilder EnableAutoMigrations()
    {
        Persistence.EnableAutoMigrations();
        return this;
    }

    /// <summary>
    /// Sets the Snowflake worker id used when <c>Endatix:Data:SnowflakeWorkerId</c> is not set.
    /// </summary>
    /// <param name="workerId">The worker id, from 0 to 1023.</param>
    /// <returns>The builder for chaining.</returns>
    public EndatixBuilder UseSnowflakeWorkerId(int workerId)
    {
        Persistence.UseSnowflakeWorkerId(workerId);
        return this;
    }

    /// <summary>
    /// Registers an Endatix module: scans its assembly for MediatR handlers, and invokes
    /// <see cref="IEndatixModule.ConfigureServices"/> during finalization.
    /// Modules implementing <see cref="IHasFeatureFlag"/> are skipped when their flag is disabled.
    /// Modules implementing <see cref="IHasFastEndpoints"/> additionally get endpoint discovery for
    /// their <see cref="IHasFastEndpoints.EndpointAssemblies"/> and contribute their FastEndpoints
    /// configuration — both only once the module is actually registered.
    /// </summary>
    /// <param name="module">The module to register.</param>
    /// <returns>The builder for chaining.</returns>
    public EndatixBuilder UseModule(IEndatixModule module)
    {
        Guard.Against.Null(module);

        if (!EndatixModuleRegistration.ShouldRegister(Configuration, module))
        {
            LogModuleSkippedByFlag(module);
            return this;
        }

        if (_modules.Any(existing => existing.Assembly == module.Assembly))
        {
            _logger.LogModuleSkippedAlreadyRegistered(module.Assembly.GetName().Name!);
            return this;
        }

        _modules.Add(module);
        Infrastructure.Messaging.AddAssembly(module.Assembly);

        if (module is IHasFastEndpoints endpointsModule)
        {
            Assembly[] endpointAssemblies = [.. endpointsModule.EndpointAssemblies];
            if (endpointAssemblies.Length > 0)
            {
                Api.ScanAssemblies(endpointAssemblies);
            }

            Api.ConfigureFastEndpoints(endpointsModule.ConfigureFastEndpoints);
        }
        else if (DeclaresEndpoints(module.Assembly))
        {
            // Endpoint discovery follows IHasFastEndpoints, so a module that ships endpoints
            // without it would serve none of them and give no clue why. Warn instead.
            _logger.LogModuleEndpointsNotDiscovered(module.Assembly.GetName().Name!);
        }

        _logger.LogModuleRegistered(module.Assembly.GetName().Name!);
        return this;
    }

    private void LogModuleSkippedByFlag(IEndatixModule module)
    {
        var assemblyName = module.Assembly.GetName().Name!;
        var featureFlag = module is IHasFeatureFlag gatedModule ? gatedModule.FeatureFlag : null;
        if (featureFlag is not null && EndatixModuleRegistration.HasNonBooleanSetting(Configuration, featureFlag))
        {
            _logger.LogModuleFeatureFlagNotBoolean(assemblyName, featureFlag);
            return;
        }

        _logger.LogModuleSkippedFeatureFlag(assemblyName, featureFlag);
    }

    /// <summary>
    /// Whether an assembly declares concrete FastEndpoints endpoints. Only used to warn about a
    /// module that ships endpoints without implementing <see cref="IHasFastEndpoints"/>; the
    /// assembly is not scanned otherwise.
    /// </summary>
    private static bool DeclaresEndpoints(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes().Any(IsConcreteEndpoint);
        }
        catch (ReflectionTypeLoadException exception)
        {
            // A module assembly with an unresolvable reference still yields the types that did
            // load, which is enough to answer the question.
            return exception.Types.Any(type => type is not null && IsConcreteEndpoint(type));
        }
    }

    private static bool IsConcreteEndpoint(Type type) =>
        !type.IsAbstract &&
        !type.IsInterface &&
        typeof(FastEndpoints.IEndpoint).IsAssignableFrom(type);

    /// <summary>
    /// Scans the specified assemblies for Entity Framework entity configurations.
    /// </summary>
    /// <param name="assemblies">The assemblies to scan.</param>
    /// <returns>The builder for chaining.</returns>
    public EndatixBuilder ScanAssembliesForEntities(params Assembly[] assemblies)
    {
        Persistence.ScanAssembliesForEntities(assemblies);
        return this;
    }

#pragma warning disable CA2254 // Setup-log relay: callers supply the message template, so it is not a fixed literal here.
    /// <summary>Logs a setup information message during host composition.</summary>
    internal void LogSetupInfo(string message, params object?[] args) =>
        _logger.LogInformation(message, args);

    /// <summary>Logs a setup warning during host composition.</summary>
    internal void LogSetupWarning(string message, params object?[] args) =>
        _logger.LogWarning(message, args);

    /// <summary>Logs a setup error during host composition.</summary>
    internal void LogSetupError(string message, params object?[] args) =>
        _logger.LogError(message, args);
#pragma warning restore CA2254

    /// <summary>
    /// Finalizes all configurations and applies pending builder configurations.
    /// </summary>
    /// <returns>The service collection for chaining.</returns>
    public IServiceCollection FinalizeConfiguration()
    {
        _logger.LogFinalizingConfiguration();

        Infrastructure.Build();

        // Idempotent: binds DataOptions on paths that skipped UseDefaults and Persistence.Build().
        Persistence.Build();

        // Deferred so that Telemetry.DisableInstrumentation(...) and WithOtlpExporter(...) apply
        // whatever order the consumer called them in.
        Telemetry.Build();

        foreach (var module in _modules)
        {
            ConfigureModule(module);
        }

        _logger.LogConfigurationFinalized();
        return Services;
    }

    private void ConfigureModule(IEndatixModule module)
    {
        var moduleBuilder = new EndatixModuleBuilder(Services, Configuration);
        var registeredBefore = Services.Count;
        module.ConfigureServices(moduleBuilder);
        if (!_keepsSchemaOf(module))
        {
            RemoveMigrationContributorsFrom(registeredBefore);
            return;
        }

        if (module is IHasDbMigrations && !moduleBuilder.MigrationContributorRegistered)
        {
            _logger.LogMigrationContributorMissing(module.Assembly.GetName().Name!);
        }
    }

    /// <summary>
    /// Limits the startup migrations to the schemas of the modules <paramref name="keepsSchemaOf"/> accepts: the other
    /// modules still register their services, but not their migration contributors.
    /// </summary>
    internal EndatixBuilder KeepSchemasOf(Func<IEndatixModule, bool> keepsSchemaOf)
    {
        _keepsSchemaOf = keepsSchemaOf;
        return this;
    }

    private void RemoveMigrationContributorsFrom(int index)
    {
        for (var i = Services.Count - 1; i >= index; i--)
        {
            if (Services[i].ServiceType == typeof(IDbContextMigrationContributor))
            {
                Services.RemoveAt(i);
            }
        }
    }

    #endregion
}
