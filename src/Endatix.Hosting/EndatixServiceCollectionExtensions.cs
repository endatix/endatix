using Ardalis.GuardClauses;
using Endatix.Framework.Configuration;
using Endatix.Framework.FeatureFlags;
using Endatix.Framework.Hosting;
using Endatix.Framework.Setup;
using Endatix.Hosting.Builders;
using Endatix.Hosting.DevTools;
using Endatix.Hosting.Options;
using Endatix.Infrastructure.FeatureFlags;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Hosting;

/// <summary>
/// Extension methods for configuring Endatix services.
/// </summary>
internal static class EndatixServiceCollectionExtensions
{
    /// <summary>
    /// Adds Endatix services to the service collection. This is the entry point for configuring Endatix.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The application configuration.</param>
    /// <returns>A builder for further configuration.</returns>
    internal static EndatixBuilder AddEndatix(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        Guard.Against.Null(services);
        Guard.Against.Null(configuration);

        // Register core framework services FIRST to ensure IAppEnvironment is available
        RegisterCoreFrameworkServices(services);

        // Register standard Endatix options
        services.AddStandardEndatixOptions(configuration).AddOutboxBroker(configuration);
        services.AddEndatixReverseProxy();
        services.AddEndatixFeatureFlags(configuration)
            .WithEndatixTargeting();
        services.AddOptions<EmbedHostOptions>()
            .Bind(configuration.GetSection(EmbedHostOptions.SectionName))
            .PostConfigure<IAppEnvironment>((opts, env) =>
            {
                opts.Enabled ??= env.IsDevelopment();
                opts.AllowLoopback ??= env.IsDevelopment();
                if (string.IsNullOrWhiteSpace(opts.HubBaseUrl))
                {
                    opts.HubBaseUrl = configuration["Endatix:Hub:HubBaseUrl"] ?? "http://localhost:3000";
                }
            });

        // Now create the logging builder which will get environment from services
        var loggingBuilder = new EndatixLoggingBuilder(services, configuration);
        _ = loggingBuilder.GetComponents();

        // Create the main builder with logging already configured
        var builder = new EndatixBuilder(services, configuration);

        return builder;
    }

    private static void RegisterCoreFrameworkServices(IServiceCollection services)
    {
        // Use the existing framework service registration that includes IAppEnvironment
        services.AddEndatixFrameworkServices();

        // Add additional core services as needed
        services.AddOptions();
        services.AddHealthChecks();
    }
}
