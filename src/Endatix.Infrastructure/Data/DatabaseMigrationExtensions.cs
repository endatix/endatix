using Endatix.Framework.Logging;
using Endatix.Framework.Modules;
using Endatix.Infrastructure.Data.Logging;
using Endatix.Infrastructure.Identity.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Data;

/// <summary>
/// Extension methods for database migrations.
/// </summary>
public static class DatabaseMigrationExtensions
{
    /// <summary>
    /// Applies database migrations for core DbContexts, then all registered
    /// <see cref="IDbContextMigrationContributor"/> instances (module opt-in).
    /// </summary>
    public static async Task ApplyDbMigrationsAsync(
        this IServiceProvider serviceProvider,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        using var scope = serviceProvider.CreateScope();
        logger.LogOperationStarted(MigrationOperations.ApplyDbMigrations);

        try
        {
            var scopedProvider = scope.ServiceProvider;

            await CoreDbContextMigrationService.MigrateCoreDbContextsAsync(scopedProvider, logger, cancellationToken);

            await MigrateContributorsAsync(scopedProvider, logger, cancellationToken);
            await CreateFirstDataProtectionKeyAsync(scopedProvider, logger, cancellationToken);

            logger.LogOperationCompleted(MigrationOperations.ApplyDbMigrations);
        }
        catch (Exception ex)
        {
            logger.LogOperationFailed(ex, MigrationOperations.ApplyDbMigrations);
            throw;
        }
    }

    private static async Task MigrateContributorsAsync(
        IServiceProvider scopedProvider,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        foreach (var contributor in scopedProvider.GetServices<IDbContextMigrationContributor>())
        {
            await contributor.MigrateAsync(scopedProvider, logger, cancellationToken);
        }
    }

    // Runs after every schema is migrated and is not fatal: without the key, the Data Protection hosted service creates
    // one at start, as it would with migrations off.
    private static async Task CreateFirstDataProtectionKeyAsync(
        IServiceProvider scopedProvider,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            await DataProtectionFirstKey.EnsureAsync(scopedProvider, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogOperationFailed(ex, MigrationOperations.CreateFirstDataProtectionKey);
        }
    }
}
