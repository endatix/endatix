using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Endatix.Api.Infrastructure;
using Endatix.Framework.FeatureFlags;
using Endatix.Framework.Modules;
using Endatix.Infrastructure.Data;
using Endatix.Modules.Integrations.Delivery;
using Endatix.Modules.Integrations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Modules.Integrations;

/// <summary>Manages individual webhook destinations while legacy senders read their original settings.</summary>
[Experimental("ENDATIX0013")]
public sealed class IntegrationsModule : IEndatixModule, IHasFeatureFlag, IHasFastEndpoints
{
    /// <summary>Default management module registration.</summary>
    public static readonly IntegrationsModule Instance = new();
    private IntegrationsModule() { }
    /// <inheritdoc/>
    public Assembly Assembly => typeof(IntegrationsModule).Assembly;
    /// <inheritdoc/>
    public string FeatureFlag => FeatureFlags.INTEGRATIONS_MODULE;

    /// <summary>Registers webhook planning, target preparation, transport and the channel's Jobs policy.
    /// Does not activate the sender, register an outbox subscriber, or replace the legacy job handler.</summary>
    public static void RegisterDeliveryComponents(IServiceCollection services) => WebHookDeliveryServices.AddComponents(services);

    /// <summary>Complete an offline handoff on a single maintenance connection. The caller closes
    /// database admissions after the connection is open and before requesting the final check.</summary>
    public static async Task<bool> CompleteWebhookCutoverAsync(IServiceProvider provider, Func<System.Data.Common.DbConnection, Task> awaitAdmissionFence, CancellationToken ct)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        await db.Database.OpenConnectionAsync(ct);
        await awaitAdmissionFence(db.Database.GetDbConnection());
        return await scope.ServiceProvider.GetRequiredService<WebHookCutover>().CompleteAsync(new DatabaseWebHookDrainFence(db), ct);
    }

    /// <inheritdoc/>
    public void ConfigureServices(EndatixModuleBuilder builder)
    {
        builder.Services.AddScoped<EndpointAccess>();
        builder.Services.AddSingleton<EndpointVisibility>();
        builder.Services.AddScoped<EndpointConfiguration>();
        builder.Services.AddScoped<EndpointList>();
        builder.Services.AddScoped<EndpointWrites>();
        builder.Services.AddScoped<EndpointEdits>();
        builder.Services.AddScoped<EndpointManagement>();
    }

    /// <summary>Expands the schema independently of management route registration during rolling upgrades.</summary>
    public static void RegisterPersistence(EndatixModuleBuilder builder)
    {
        if (DatabaseProviderResolver.IsPostgreSql(builder.Configuration))
        {
            RegisterContext<IntegrationsPostgreSqlDbContext>(builder);
        }
        else
        {
            RegisterContext<IntegrationsSqlServerDbContext>(builder);
        }
        builder.Services.AddSingleton<Endatix.Infrastructure.Features.WebHooks.IWebHookAuthorityStore, Endatix.Infrastructure.Features.WebHooks.WebHookAuthorityStore>();
        builder.Services.AddDataProtection();
        builder.Services.AddScoped<ISecretProtector, SecretProtector>();
        builder.Services.AddScoped<EndpointHeaders>();
        builder.Services.AddScoped<ImportedEndpoints>();
        RegisterReconciliation(builder.Services);
    }

    private static void RegisterReconciliation(IServiceCollection services)
    {
        services.AddScoped<EndpointOwnerLock>();
        services.AddScoped<EndpointOwnerReconciliation>();
        services.AddScoped<EndpointOwnerScan>();
        services.AddScoped<EndpointBackfill>();
        services.AddScoped<WebHookCutover>();
        services.AddScoped<NativeOwnerProjection>();
        services.AddScoped<FinalWebHookSettings>();
        services.AddScoped<Endatix.Infrastructure.Features.WebHooks.IWebHookStoreProvisioner, FreshWebHookStore>();
        services.AddSingleton<IDbContextMigrationContributor, EndpointBackfillContributor>();
    }

    private static void RegisterContext<T>(EndatixModuleBuilder builder) where T : IntegrationsDbContext
    {
        builder.AddDbContextWithMigrations<T>(options =>
        {
            options.Schema = IntegrationsDbContext.SCHEMA;
            options.MigrationsAssembly = typeof(T).Assembly.GetName().Name!;
            options.PostgreSqlMigrationsNamespace = options.SqlServerMigrationsNamespace =
                "Endatix.Modules.Integrations.Persistence.Migrations";
        });
        builder.Services.AddScoped<IntegrationsDbContext>(sp => sp.GetRequiredService<T>());
    }
}
