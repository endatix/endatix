using Endatix.Framework.Modules;
using Endatix.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Modules.Delivery.Persistence;

internal static class DeliveryDatabase
{
    internal static void Register(EndatixModuleBuilder builder)
    {
        if (DatabaseProviderResolver.IsPostgreSql(builder.Configuration))
        {
            Register<DeliveryPostgreSqlDbContext>(builder);
        }
        else
        {
            Register<DeliverySqlServerDbContext>(builder);
        }
    }

    private static void Register<T>(EndatixModuleBuilder builder) where T : DeliveryDbContext
    {
        builder.AddDbContextWithMigrations<T>(options =>
        {
            options.Schema = DeliveryDbContext.SCHEMA;
            options.ConnectionStringName = ConnectionName(builder.Configuration);
            options.MigrationsAssembly = typeof(T).Assembly.GetName().Name!;
            options.SqlServerMigrationsNamespace = options.PostgreSqlMigrationsNamespace =
                "Endatix.Modules.Delivery.Persistence.Migrations";
        });
        builder.Services.AddScoped<DeliveryDbContext>(sp => sp.GetRequiredService<T>());
    }

    internal static string DesignTimeConnection()
    {
        var config = ModuleDesignTimeConfiguration.Build();
        return ModuleDesignTimeConfiguration.GetConnectionString(config, ConnectionName(config));
    }

    private static string ConnectionName(IConfiguration configuration) =>
        configuration["Endatix:Delivery:ConnectionStringName"] ?? "DefaultConnection";
}
