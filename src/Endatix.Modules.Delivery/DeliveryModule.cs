using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Framework.Modules;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Modules.Delivery.Contracts;
using Endatix.Modules.Delivery.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Modules.Delivery;

/// <summary>Stores delivery snapshots and history and runs registered targets through Jobs.</summary>
[Experimental("ENDATIX0014")]
public sealed class DeliveryModule : IEndatixModule
{
    /// <summary>Default module registration.</summary>
    public static readonly DeliveryModule Instance = new();
    private DeliveryModule() { }
    /// <inheritdoc/>
    public Assembly Assembly => typeof(DeliveryModule).Assembly;

    /// <inheritdoc/>
    public void ConfigureServices(EndatixModuleBuilder builder)
    {
        DeliveryDatabase.Register(builder);
        builder.Services.AddScoped<IDeliveryPlanner, DeliveryPlanner>();
        builder.Services.AddScoped<DeliveryPlanning>();
        builder.Services.AddScoped<DeliveryDispatch>();
        builder.Services.AddScoped<DeliveryAdvancement>();
        builder.Services.AddScoped<DeliveryWrites>();
        builder.Services.AddScoped<DeliveryTargets>();
        builder.Services.AddScoped<DeliveryPreparation>();
        builder.Services.AddScoped<DeliveryAttempts>();
        builder.Services.AddSingleton<DeliveryJobTypes>();
        builder.Services.AddScoped<DeliveryJobHandler>();
        builder.Services.AddScoped<IDeliveryWorkerPort, DeliveryWorker>();
        builder.Services.AddBackgroundJobHandler<DeliveryJobHandler, RunPayload>(new() { RetentionDays = 3 });
        builder.Services.AddScoped<DeliveryExhaustion>();
        builder.Services.AddScoped<IJobDeadLetterHandler>(sp => sp.GetRequiredService<DeliveryExhaustion>());
        RegisterMaintenance(builder.Services);
    }

    private static void RegisterMaintenance(IServiceCollection services)
    {
        services.AddScoped<ExhaustionCheck>();
        services.AddKeyedSingleton<ScanCursor>(typeof(DeliveryReconciliation));
        services.AddKeyedSingleton<ScanCursor>(typeof(PendingDispatch));
        services.AddRecurringJob<PendingDispatch>("DeliveryDispatch", "0 * * * * ?");
        services.AddRecurringJob<DeliveryReconciliation>("DeliveryReconciliation", "0 * * * * ?");
        services.AddRecurringJob<DeliveryRetention>("DeliveryRetention", "0 */5 * * * ?");
    }
}
