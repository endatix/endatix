using Ardalis.GuardClauses;
using Endatix.Hosting.Builders;
using Endatix.Hosting.Roles;
using Microsoft.Extensions.Hosting;

namespace Endatix.Hosting;

/// <summary>
/// Extension methods for configuring Endatix with IHostBuilder.
/// </summary>
public static class EndatixHostBuilderExtensions
{
    /// <summary>
    /// Configures Endatix services with default settings.
    /// </summary>
    /// <param name="hostBuilder">The host builder.</param>
    /// <returns>The host builder for chaining.</returns>
    /// <example>
    /// builder.Host.ConfigureEndatix();
    /// </example>
    public static IHostBuilder ConfigureEndatix(this IHostBuilder hostBuilder)
    {
        Guard.Against.Null(hostBuilder);

        // Use a basic configure services action to get the configuration and register Endatix
        hostBuilder.ConfigureServices((context, services) =>
        {
            // Create the Endatix builder
            var builder = services.AddEndatix(context.Configuration);
            
            // Apply defaults
            builder.UseDefaults();
            
            // Finalize all configurations to ensure proper initialization
            builder.FinalizeConfiguration();
        });

        return hostBuilder;
    }

    /// <summary>
    /// Configures Endatix services with custom options.
    /// </summary>
    /// <param name="hostBuilder">The host builder.</param>
    /// <param name="configureAction">The action to configure the Endatix builder.</param>
    /// <returns>The host builder for chaining.</returns>
    /// <example>
    /// builder.Host.ConfigureEndatix(endatix => {
    ///     endatix.Infrastructure.Messaging.Configure(options => {
    ///         options.IncludeLoggingPipeline = true;
    ///     });
    ///     endatix.UseSqlServer&lt;AppDbContext&gt;();
    /// });
    /// </example>
    public static IHostBuilder ConfigureEndatix(this IHostBuilder hostBuilder, Action<EndatixBuilder> configureAction)
    {
        Guard.Against.Null(hostBuilder);
        Guard.Against.Null(configureAction);

        hostBuilder.ConfigureServices((context, services) =>
        {
            // Create the Endatix builder
            var builder = services.AddEndatix(context.Configuration);
            
            // Apply the configuration action
            configureAction(builder);
            
            // Finalize all configurations to ensure proper initialization
            builder.FinalizeConfiguration();
        });
        
        return hostBuilder;
    }
    
    /// <summary>
    /// First applies default settings, then applies custom configuration.
    /// </summary>
    /// <param name="hostBuilder">The host builder.</param>
    /// <param name="configureAction">Action to configure Endatix services after defaults.</param>
    /// <returns>The host builder for chaining.</returns>
    /// <example>
    /// builder.Host.ConfigureEndatixWithDefaults(endatix => {
    ///     endatix.Infrastructure.Identity.Configure(options => {
    ///         options.RequireConfirmedEmail = true;
    ///     });
    /// });
    /// </example>
    public static IHostBuilder ConfigureEndatixWithDefaults(
        this IHostBuilder hostBuilder,
        Action<EndatixBuilder> configureAction)
    {
        Guard.Against.Null(hostBuilder);
        Guard.Against.Null(configureAction);

        return hostBuilder.ConfigureEndatix(builder =>
        {
            // First apply defaults
            builder.UseDefaults();

            // Then apply custom configuration
            configureAction(builder);
        });
    }

    /// <summary>
    /// Configures a jobs host: it runs background jobs and relays pending outbox rows into them, maps only the liveness
    /// and readiness probes (with <see cref="EndatixApplicationBuilderExtensions.UseEndatixJobs"/>), migrates only the
    /// <c>jobs</c> schema, and starts without the API's signing keys. Several can run beside the hosts that serve the
    /// API, on one database, each with its own <c>Endatix:Data:SnowflakeWorkerId</c>.
    /// </summary>
    /// <remarks>
    /// It always runs jobs and relays the outbox: <c>Endatix:BackgroundJobs:RunInProcess</c> and
    /// <c>Endatix:Outbox:RunInProcess</c> are set to true in the host's configuration, and a value other than true is
    /// ignored with a warning at startup. Call it after every configuration source is added: the host refuses to start
    /// when a later source, or a write to the configuration after the call, sets either setting to something other than
    /// true. If the sources are rebuilt after such a write, the role's value wins again and the host warns instead.
    /// </remarks>
    /// <param name="hostBuilder">The host builder.</param>
    /// <returns>The host builder for chaining.</returns>
    /// <example>
    /// builder.Host.ConfigureEndatixJobs();
    /// var app = builder.Build();
    /// app.UseEndatixJobs();
    /// </example>
    public static IHostBuilder ConfigureEndatixJobs(this IHostBuilder hostBuilder)
    {
        Guard.Against.Null(hostBuilder);

        hostBuilder.ConfigureAppConfiguration((_, configuration) => RunInProcessSettings.Force(configuration, HostRole.Jobs));
        hostBuilder.ConfigureServices((context, services) =>
        {
            var builder = services.AddEndatix(context.Configuration);
            JobsRole.Compose(builder);
            builder.FinalizeConfiguration();
        });

        return hostBuilder;
    }

    /// <summary>
    /// Configures an API host: it serves the API and the health endpoints as <see cref="ConfigureEndatix(IHostBuilder)"/>
    /// does (with <see cref="EndatixApplicationBuilderExtensions.UseEndatix(Microsoft.AspNetCore.Builder.IApplicationBuilder)"/>),
    /// and enqueues jobs, but runs none and relays no outbox row: a jobs host, configured with
    /// <see cref="ConfigureEndatixJobs"/>, does both. It migrates every schema but <c>jobs</c>, which the jobs host owns.
    /// </summary>
    /// <remarks>
    /// <c>Endatix:BackgroundJobs:RunInProcess</c> and <c>Endatix:Outbox:RunInProcess</c> are set to false in the host's
    /// configuration, and a value other than false is ignored with a warning at startup. Call it after every
    /// configuration source is added: the host refuses to start when a later source, or a write to the configuration
    /// after the call, sets either setting to something other than false. If the sources are rebuilt after such a write,
    /// the role's value wins again and the host warns instead.
    /// </remarks>
    /// <param name="hostBuilder">The host builder.</param>
    /// <returns>The host builder for chaining.</returns>
    /// <example>
    /// builder.Host.ConfigureEndatixApi();
    /// var app = builder.Build();
    /// app.UseEndatix();
    /// </example>
    public static IHostBuilder ConfigureEndatixApi(this IHostBuilder hostBuilder)
    {
        Guard.Against.Null(hostBuilder);

        hostBuilder.ConfigureAppConfiguration((_, configuration) => RunInProcessSettings.Force(configuration, HostRole.Api));
        hostBuilder.ConfigureServices((context, services) =>
        {
            var builder = services.AddEndatix(context.Configuration);
            ApiRole.Compose(builder);
            builder.FinalizeConfiguration();
        });

        return hostBuilder;
    }
}
