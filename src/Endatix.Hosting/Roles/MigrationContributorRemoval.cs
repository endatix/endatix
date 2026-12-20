using Endatix.Framework.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Hosting.Roles;

internal static class MigrationContributorRemoval
{
    /// <summary>Removes the migration contributors registered at <paramref name="index"/> or later.</summary>
    public static void RemoveMigrationContributorsFrom(this IServiceCollection services, int index)
    {
        for (var i = services.Count - 1; i >= index; i--)
        {
            if (services[i].ServiceType == typeof(IDbContextMigrationContributor))
            {
                services.RemoveAt(i);
            }
        }
    }
}
