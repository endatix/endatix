using System.Diagnostics.CodeAnalysis;
using System.Threading.RateLimiting;
using Endatix.Core;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Abstractions.Exporting;
using Endatix.Core.Branding;
using Endatix.Core.Common;
using Endatix.Core.Configuration;
using Endatix.Core.Features.Email;
using Endatix.Core.Features.WebHooks;
using Endatix.Core.Infrastructure;
using Endatix.Infrastructure.Branding;
using Endatix.Infrastructure.Caching;
using Endatix.Infrastructure.Email;
using Endatix.Infrastructure.Exporting.Exporters.Submissions;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Integrations.Slack;
using Endatix.Infrastructure.Setup;
using Endatix.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extensions to install Endatix.Infrastructure services
/// For all options check <see cref="ConfigurationOptions"/>
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds core infrastructure services needed for the infrastructure layer.
    /// </summary>
    /// <param name="services">The service collection to add the services to.</param>
    /// <returns>The service collection with the services added.</returns>
    public static IServiceCollection AddCoreInfrastructure(this IServiceCollection services)
    {
        services.AddHybridCache();
        services.AddScoped<IPublicTenantCacheInvalidator, PublicTenantCacheInvalidator>();
        services.AddSingleton<IDateTimeProvider, DateTimeProvider>();
        services.AddHttpContextAccessor();
        AddSlackNotifications(services);

        services.AddOptions<HubSettings>()
                 .BindConfiguration(HubSettings.SectionName)
                 .ValidateOnStart();

        return services;
    }

    // Slack's own client, so a post does not change or share the default client. It does not retry: the job does,
    // so its attempt budget is the number of posts a channel can receive.
    private static void AddSlackNotifications(IServiceCollection services)
    {
        // AddCoreInfrastructure is public and was safe to call twice; registering the work twice would throw.
        if (services.Any(descriptor => descriptor.ServiceType == typeof(SlackNotificationOutboxHandler)))
        {
            return;
        }

        services.AddHttpClient(SlackClient.HttpClientName, client => client.Timeout = SlackClient.ApiTimeout);
        services.AddScoped<SlackClient>();
        services.AddScoped<SlackTargets>();
        services.AddOutboxWork<SlackNotificationOutboxHandler, SlackConfiguredFilter>();
    }

    /// <summary>
    /// Add specific Email sender implementation, which will also register configuration for the AppSettings and configure the DI container
    /// </summary>
    /// <typeparam name="TEmailSender">Must implement <c>IEmailSender</c> and <c>IHasInstallLogic</c></typeparam>
    /// <typeparam name="TSettings">The POCO class that will be used for storing the configuration</typeparam>
    /// <param name="services"></param>
    /// <returns>Services ready to follow the AddServices pattern</returns>
    public static IServiceCollection AddEmailSender<TEmailSender, TSettings>(this IServiceCollection services)
           where TEmailSender : class, IEmailSender, IHasConfigSection<TSettings>
           where TSettings : class
    {
        // Configure settings
        services.AddOptions<TSettings>()
                .BindConfiguration($"Endatix:Integrations:Email:{typeof(TSettings).Name}")
                .ValidateOnStart();

        // Register the email sender and invoke the initialization delegate
        if (typeof(IPluginInitializer).IsAssignableFrom(typeof(TEmailSender)))
        {
            var initializer = typeof(TEmailSender).GetProperty(nameof(IPluginInitializer.InitializationDelegate))?.GetValue(null) as Action<IServiceCollection>;

            initializer?.Invoke(services);
        }

        AddEmailTemplateRenderer(services);
        services.AddScoped<IEmailSender, TEmailSender>();

        return services;
    }

    /// <summary>
    /// Registers the <see cref="DeploymentBrand"/>: the mounted brand pack when the white-labeling flag is on,
    /// otherwise the built-in brand.
    /// </summary>
    /// <remarks>
    /// The pack is read here, while the host is built, and not in a factory: a factory would first run on the
    /// first email, and an invalid pack must stop startup instead (<see cref="BrandPackException"/>).
    /// </remarks>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configuration">The host configuration holding the flag and <c>ENDATIX_BRAND_DIR</c>.</param>
    /// <returns>The configured service collection.</returns>
    [Experimental("ENDATIX0003")]
    public static IServiceCollection AddDeploymentBrand(this IServiceCollection services, IConfiguration configuration)
    {
        // Replace, not TryAdd: an email sender added first leaves a lazy fallback that must not win.
        List<string> warnings = [];
        services.Replace(ServiceDescriptor.Singleton(BrandPackLoader.Load(configuration, warnings)));
        return services.AddHostedService(provider => new BrandPackWarnings(
            warnings,
            configuration,
            provider.GetRequiredService<ILogger<BrandPackWarnings>>()));
    }

    // For a host that adds an email sender or the template settings without Integrations.UseDefaults():
    // the renderer and the composer need a brand. The pack is read when the host starts (DeploymentBrandStartupCheck),
    // so an invalid pack still stops startup instead of failing every email, and its warnings are logged then.
    private static void AddDeploymentBrandFallback(IServiceCollection services)
    {
        services.TryAddSingleton(LoadFallbackBrand);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DeploymentBrandStartupCheck>());
    }

    private static DeploymentBrand LoadFallbackBrand(IServiceProvider provider)
    {
        List<string> warnings = [];
        var logger = provider.GetService<ILogger<BrandPackWarnings>>();
        var brand = BrandPackLoader.Load(provider.GetRequiredService<IConfiguration>(), warnings, logger);
        foreach (var warning in warnings)
        {
            logger?.LogBrandPackFieldIgnored(warning);
        }

        return brand;
    }

    // The sender and the variables are factories over the registered brand, so AddDeploymentBrand may come before
    // or after them.
    private static void AddEmailIdentity(IServiceCollection services)
    {
        AddDeploymentBrandFallback(services);
        // The renderer and the composer need the variables, also when the host supplies its own sender.
        services.TryAddSingleton(provider => EmailVariables.From(provider.GetRequiredService<DeploymentBrand>()));
        if (services.Any(descriptor => descriptor.ServiceType == typeof(DeploymentSender)))
        {
            return;
        }

        services.AddOptions<EmailSenderSettings>()
                .BindConfiguration(EmailSenderSettings.SectionName)
                .Validate(EmailSenderSettingsRules.AreValid, EmailSenderSettingsRules.Message)
                .ValidateOnStart();
        services.AddSingleton(provider => DeploymentSender.From(
            provider.GetRequiredService<IOptions<EmailSenderSettings>>().Value,
            provider.GetRequiredService<DeploymentBrand>(),
            DeprecatedSmtpSender.Read(provider.GetRequiredService<IOptions<SmtpSettings>>().Value)));
        services.AddHostedService<DeprecatedSmtpSender>();
    }

    private static void AddEmailTemplateRenderer(IServiceCollection services)
    {
        AddEmailIdentity(services);
        services.TryAddScoped<EmailTemplateRenderer>();
    }

    /// <summary>
    /// Adds email template settings configuration to the service collection.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>The configured service collection.</returns>
    public static IServiceCollection AddEmailTemplateSettings(this IServiceCollection services)
    {
        services.AddOptions<EmailTemplateSettings>()
                .BindConfiguration("Endatix:EmailTemplates")
#pragma warning disable CS0618 // Keep wiring the HubUrl←HubBaseUrl shim until the obsolete config key is removed
                .PostConfigure<IOptions<HubSettings>>(HandleLegacyHubUrl)
#pragma warning restore CS0618
                .ValidateOnStart();

        // Exposes the POCO to Core handlers without pulling IOptions into Core.Remove once settings are persisted in the database.
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<EmailTemplateSettings>>().Value);

        AddEmailIdentity(services);
        services.AddScoped<IEmailTemplateService, EmailTemplateService>();

        return services;
    }

    /// <summary>
    /// Using this will register centralized MediatR pipeline logic based of the LoggingPipelineBehavior class
    /// </summary>
    /// <param name="options">MediatRConfigOptions options</param>
    /// <returns>The updated MediatRConfigOptions</returns>
    public static MediatRConfigOptions UsePipelineLogging(this MediatRConfigOptions options)
    {
        options.IncludeLoggingPipeline = true;
        return options;
    }

    /// <summary>
    /// This method adds WebHook processing services to the specified <see cref="IServiceCollection"/> instance.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> instance to configure.</param>
    /// <returns>The configured <see cref="IServiceCollection"/> instance.</returns>
    public static IServiceCollection AddWebHookProcessing(this IServiceCollection services)
    {
        services.AddWebHookJobProcessing();
        services.AddSingleton<IBackgroundTasksQueue, BackgroundTasksQueue>();
        services.AddScoped<IWebHookService, BackgroundTaskWebHookService>();
        AddWebHookServerClient(services);
        services.AddHostedService<WebHookBackgroundWorker>();
        return services;
    }

    private static void AddWebHookServerClient(IServiceCollection services)
    {
        services.AddHttpClient<WebHookServer>((serviceProvider, client) =>
               {
                   var webHookSettings = serviceProvider.GetRequiredService<IOptions<WebHookSettings>>().Value;

                   client.Timeout = TimeSpan.FromSeconds(webHookSettings.ServerSettings.PipelineTimeoutInSeconds);
                   client.DefaultRequestHeaders.UserAgent.ParseAdd(WebHookRequestHeaders.Constants.ENDATIX_USER_AGENT);
               })
               .ConnectToPublicAddressesOnly()
               .AddResilienceHandler("webhook-resilience", static (builder, context) =>
               {
                   var webHookSettings = context.ServiceProvider.GetRequiredService<IOptions<WebHookSettings>>().Value;

                   builder.AddRetry(new HttpRetryStrategyOptions
                   {
                       BackoffType = DelayBackoffType.Exponential,
                       Delay = TimeSpan.FromSeconds(webHookSettings.ServerSettings.Delay),
                       MaxRetryAttempts = webHookSettings.ServerSettings.RetryAttempts,
                       UseJitter = true,
                       ShouldHandle = WebHookRetryPredicate.ShouldRetry
                   });
                   builder.AddTimeout(TimeSpan.FromSeconds(webHookSettings.ServerSettings.AttemptTimeoutInSeconds));
                   builder.AddConcurrencyLimiter(new ConcurrencyLimiterOptions
                   {
                       PermitLimit = webHookSettings.ServerSettings.MaxConcurrentRequests,
                       QueueLimit = webHookSettings.ServerSettings.MaxQueueSize
                   });
               });
    }

    /// <summary>
    /// Adds the webhook services of <see cref="AddWebHookProcessing"/> without <see cref="IWebHookService"/>, the
    /// in-memory queue it fills, the <see cref="WebHookBackgroundWorker"/> that drains it, and its typed
    /// <see cref="WebHookServer"/> client, for a host that delivers webhooks only as background jobs.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> instance to configure.</param>
    /// <returns>The configured <see cref="IServiceCollection"/> instance.</returns>
    internal static IServiceCollection AddWebHookJobProcessing(this IServiceCollection services)
    {
        services.AddOptions<WebHookSettings>()
               .BindConfiguration("Endatix:WebHooks")
               .ValidateDataAnnotations();
        services.AddScoped<WebHookEventConfigReader>();
        // Registered with Add, not TryAdd, so it wins over the public-only default a guarded client registers first.
        services.AddSingleton(serviceProvider => new OutboundAddressPolicy(
            serviceProvider.GetRequiredService<IOptions<WebHookSettings>>().Value.ServerSettings.AllowPrivateNetworkTargets));
        services.AddHostedService<PrivateNetworkTargetsStartupWarning>();
        AddWebHookJobDelivery(services);

        return services;
    }

    // Eight attempts doubling from 10 seconds keep retrying for about 21 minutes, so an endpoint that is down for a
    // few minutes still gets its delivery. A delivery mostly waits on the receiver, so a node runs four at once.
    private static readonly BackgroundJobTypeDefaults WebHookDeliveryDefaults = new()
    {
        MaxAttempts = 8,
        MaxRuntimeMinutes = 5,
        BackoffBaseSeconds = 10,
        BackoffCapSeconds = 3600,
        RetentionDays = 3,
        MaxConcurrency = 4,
    };

    // Webhooks as background jobs: one job per endpoint, each POSTing once per attempt. Its client is the webhook
    // client without the retry, so the job's attempt budget is the number of POSTs an endpoint receives rather than
    // that budget times the client's retries. The handler only runs where the Jobs module is registered.
    private static void AddWebHookJobDelivery(IServiceCollection services)
    {
        AddWebHookJobHttpClient(services);
        services.AddBackgroundJobHandler<WebHookDeliveryJobHandler, WebHookDeliveryPayload>(WebHookDeliveryDefaults);
        foreach (var eventType in WebHookEvents.EventTypes)
        {
            services.AddOutboxJobSubscription<WebHookDeliveryPayload, WebHookEndpointExpander>(eventType);
        }
    }

    private static void AddWebHookJobHttpClient(IServiceCollection services) =>
        services.AddHttpClient(WebHookDeliveryJobHandler.HttpClientName, (serviceProvider, client) =>
               {
                   var webHookSettings = serviceProvider.GetRequiredService<IOptions<WebHookSettings>>().Value;

                   client.Timeout = TimeSpan.FromSeconds(webHookSettings.ServerSettings.PipelineTimeoutInSeconds);
                   client.DefaultRequestHeaders.UserAgent.ParseAdd(WebHookRequestHeaders.Constants.ENDATIX_USER_AGENT);
               })
               .ConnectToPublicAddressesOnly()
               .AddResilienceHandler("webhook-job-resilience", static (builder, context) =>
               {
                   var webHookSettings = context.ServiceProvider.GetRequiredService<IOptions<WebHookSettings>>().Value;

                   builder.AddTimeout(TimeSpan.FromSeconds(webHookSettings.ServerSettings.AttemptTimeoutInSeconds));
                   builder.AddConcurrencyLimiter(new ConcurrencyLimiterOptions
                   {
                       PermitLimit = webHookSettings.ServerSettings.MaxConcurrentRequests,
                       QueueLimit = webHookSettings.ServerSettings.MaxQueueSize
                   });
               });

    /// <summary>
    /// Adds a value transformer to the export pipeline. Transformers run in registration order for JSON columns.
    /// When an exporter requests <c>IEnumerable&lt;IValueTransformer&gt;</c>, the default DI container automatically returns
    /// all registered <see cref="IValueTransformer"/> implementations in registration order.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <typeparam name="T">The transformer type implementing <see cref="IValueTransformer"/>.</typeparam>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddExportTransformer<T>(this IServiceCollection services)
        where T : class, IValueTransformer
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValueTransformer, T>());
        return services;
    }

    /// <summary>
    /// Registers an exporter as both <see cref="IExporter{T}"/> and <see cref="IExporter"/> interfaces.
    /// </summary>
    /// <param name="services">The service collection to register the exporter on.</param>
    /// <typeparam name="T">The type of records to export.</typeparam>
    /// <typeparam name="TExporter">The exporter type to register.</typeparam>
    /// <returns>The service collection with the exporter registered.</returns>
    public static IServiceCollection AddExporter<T, TExporter>(this IServiceCollection services)
        where T : class, IExportItem
        where TExporter : class, IExporter<T>
    {
        services.AddScoped<TExporter>();
        services.AddScoped<IExporter<T>>(sp => sp.GetRequiredService<TExporter>());
        services.AddScoped<IExporter>(sp => sp.GetRequiredService<TExporter>());

        return services;
    }


#pragma warning disable S1133 // Kept obsolete for callers-only / tombstone policy (Loop A #1472); removal is a separate decision.
    [Obsolete("Sets the HubUrl from the HubSettings.HubBaseUrl if the HubUrl is not set. Will be removed in the future.")]
#pragma warning restore S1133
    private static void HandleLegacyHubUrl(EmailTemplateSettings options, IOptions<HubSettings> hubSettings)
    {
        if (!string.IsNullOrWhiteSpace(options.HubUrl))
        {
            return;
        }

        if (hubSettings.Value.HubBaseUrl is { Length: > 0 } hubBaseUrl)
        {
            options.HubUrl = hubBaseUrl;
        }
    }
}
