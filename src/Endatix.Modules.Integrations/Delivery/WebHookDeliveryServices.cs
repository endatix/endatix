using Endatix.Core.Features.WebHooks;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Endatix.Modules.Integrations.Delivery;

internal static class WebHookDeliveryServices
{
    internal const string JOB = "WebHookDeliveryRun";

    // Registers the target and its policy only. Selecting the outbox subscriber
    // and enabling the converter belong to the authority handoff.
    internal static void AddComponents(IServiceCollection services)
    {
        services.AddScoped<WebHookPlanner>();
        services.AddScoped<WebHookConversion>();
        services.AddScoped<LegacyProjectionChange>();
        services.AddScoped<LegacyOwnerEdit>();
        services.AddScoped<LegacyOwnerTransaction>();
        services.AddScoped<LegacyWebHookEnrollment>();
        services.AddScoped<LegacyWebHookHistory>();
        services.AddScoped<IDeliveryTarget, WebHookTarget>();
        RegisterTransport(services);
        services.AddBackgroundJobTypeDefaults(JOB, new()
        {
            MaxAttempts = 8,
            RetryDelaysSeconds = [5, 300, 1800, 7200, 18000, 36000, 36000],
            MaxConcurrency = 4,
            RetentionDays = 3,
            MaxRuntimeMinutes = 5
        });
    }

    private static void RegisterTransport(IServiceCollection services)
    {
        var clientBuilder = services.AddHttpClient<WebHookTransport>((sp, client) =>
        {
            var settings = sp.GetRequiredService<IOptions<WebHookSettings>>().Value.ServerSettings;
            client.Timeout = TimeSpan.FromSeconds(Math.Min(settings.AttemptTimeoutInSeconds, settings.PipelineTimeoutInSeconds));
            client.DefaultRequestHeaders.UserAgent.ParseAdd(WebHookRequestHeaders.Constants.ENDATIX_USER_AGENT);
        });
#pragma warning disable EXTEXP0001 // A host-wide resilience default must never add POST retries inside a Jobs attempt.
        clientBuilder.RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
        clientBuilder.ConnectToPublicAddressesOnly().RemoveAllLoggers();
    }
}
