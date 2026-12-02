using Endatix.Core.Entities;
using Endatix.Core.Features.WebHooks;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Forms.Create;
using Endatix.Core.UseCases.Forms.PartialUpdate;
using Endatix.Core.UseCases.Forms.Update;
using Endatix.Core.UseCases.TenantSettings;
using Endatix.Core.UseCases.TenantSettings.PartialUpdate;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Integrations.Persistence;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Endatix.Modules.Integrations.Delivery;

internal static class WebHookDeliveryServices
{
    internal const string JOB = "WebHookDeliveryRun";

    // Registers the target and its policy only. Selecting the outbox subscriber
    // and enabling the converter belong to the authority handoff.
    internal static void AddComponents(IServiceCollection services)
    {
        if (services.Any(s => s.ServiceType == typeof(IRowWebHookChannel)))
        {
            return;
        }
        RegisterChannel(services);
        services.AddScoped<WebHookPlanner>();
        services.AddScoped<WebHookConversion>();
        services.AddScoped<ConvertedDestinationStore>();
        services.AddScoped<OriginalDestinationLease>();
        services.AddScoped<WebHookRequestPreparation>();
        services.AddScoped<WebHookEndpointPreparation>();
        services.AddScoped<WebHookRequestSigning>();
        RegisterOwnerEdits(services);
        RegisterTarget(services);
    }

    private static void RegisterTarget(IServiceCollection services)
    {
        services.AddScoped<LegacyWebHookEnrollment>();
        services.AddScoped<LegacyWebHookHistory>();
        services.AddScoped<IDeliveryTarget, WebHookTarget>();
        services.AddSingleton<WebHookHttpClient>();
        services.AddScoped<WebHookTransport>();
        services.AddBackgroundJobTypeDefaults(JOB, new()
        {
            MaxAttempts = 8,
            RetryDelaysSeconds = [5, 300, 1800, 7200, 18000, 36000, 36000],
            MaxConcurrency = 4,
            RetentionDays = 3,
            MaxRuntimeMinutes = 5
        });
    }

    private static void RegisterChannel(IServiceCollection services)
    {
        services.AddScoped<IRowWebHookChannel, RowWebHookChannel>();
        services.AddScoped<ConvertWebHookJob>();
        services.TryAddScoped<OutboxJobMessages>();
        services.AddSingleton(new OutboxWorkRegistration<WebHookPlanner>(null, null));
        services.AddBackgroundJobHandler<OutboxJobHandler<WebHookPlanner>, OutboxMessageJob<WebHookPlanner>>();
    }

    private static void RegisterOwnerEdits(IServiceCollection services)
    {
        services.AddScoped<IWebHookRowAuthority>(sp => sp.GetRequiredService<WebHookCutover>());
        services.AddScoped<LegacyProjectionChange>();
        services.AddScoped<LegacyOwnerEdit>();
        services.AddScoped<LegacyOwnerTransaction>();
        services.AddScoped<LegacyRowChanges>();
        services.AddScoped<IWebHookMembershipWriter, RowMembershipWriter>();
        services.AddScoped<IRowWebHookOwners, RowWebHookOwners>();
        services.AddScoped<IRowWebHookTest, RowWebHookTest>();
        services.AddScoped<WebHookTestPost>();
        services.AddScoped<IPipelineBehavior<UpdateFormCommand, Result<Form>>, WebHookOwnerCommand<UpdateFormCommand, Form>>();
        services.AddScoped<IPipelineBehavior<CreateFormCommand, Result<Form>>, CreateFormEndpoints>();
        services.AddScoped<IPipelineBehavior<PartialUpdateFormCommand, Result<Form>>, WebHookOwnerCommand<PartialUpdateFormCommand, Form>>();
        services.AddScoped<IPipelineBehavior<PartialUpdateTenantSettingsCommand, Result<TenantSettingsDto>>,
            WebHookOwnerCommand<PartialUpdateTenantSettingsCommand, TenantSettingsDto>>();
    }

}
