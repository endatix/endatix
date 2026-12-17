using Endatix.Framework.Logging;
using Endatix.Framework.Modules;
using Endatix.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Hosting.Roles;

/// <summary>
/// Applies at startup the migrations of the module schemas a host keeps, through their
/// <see cref="IDbContextMigrationContributor"/>s, and never those of the core contexts, which another host owns.
/// </summary>
internal sealed class ModuleSchemaMigrationService(
    IServiceProvider services,
    IOptions<DataOptions> options,
    ILogger<ModuleSchemaMigrationService> logger) : IHostedService
{
    private const string OPERATION = "Module schema migrations";

    // A failure is rethrown after it is logged: the scheduler cannot start on a jobs schema that is not there.
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.EnableAutoMigrations)
        {
            logger.LogOperationSkipped(OPERATION, "automatic migrations are off");
            return;
        }

        try
        {
            await MigrateEveryContributorAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogOperationFailed(exception, OPERATION);
            throw;
        }

        logger.LogOperationCompleted(OPERATION);
    }

    private async Task MigrateEveryContributorAsync(CancellationToken cancellationToken)
    {
        using var scope = services.CreateScope();
        foreach (var contributor in scope.ServiceProvider.GetServices<IDbContextMigrationContributor>())
        {
            await contributor.MigrateAsync(scope.ServiceProvider, logger, cancellationToken);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
