using System.Diagnostics;
using Endatix.Framework.Logging;
using Endatix.Infrastructure.Data.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Data;

/// <summary>
/// Shared EF Core migration execution for startup migration phases.
/// </summary>
internal static class DbContextMigrationRunner
{
    private static readonly TimeSpan _pendingLookupTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Applies EF Core migrations for a registered DbContext at application startup.
    /// </summary>
    /// <typeparam name="TContext">The database context type.</typeparam>
    /// <param name="scopedProvider">The scoped service provider.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static async Task MigrateAsync<TContext>(
        IServiceProvider scopedProvider,
        ILogger logger,
        CancellationToken cancellationToken = default)
        where TContext : DbContext
    {
        DbContext? dbContext = scopedProvider.GetService<TContext>();
        if (dbContext is null)
        {
            var contextName = typeof(TContext).Name;
            var message =
                $"{contextName} is not registered in the service provider. " +
                "Startup migrations cannot run without the DbContext registration for the active provider.";
            logger.LogDbContextNotRegistered(contextName);
            throw new InvalidOperationException(message);
        }

        EnsureHasMigrations(dbContext, logger);

        try
        {
            await ApplyPendingAsync(dbContext, logger, cancellationToken);
        }
        catch (Exception ex) when (!IsHostStopping(scopedProvider, cancellationToken))
        {
            await LogFailureAsync(dbContext, logger, ex);
            throw;
        }
    }

    private static void EnsureHasMigrations(DbContext dbContext, ILogger logger)
    {
        if (!dbContext.Database.GetMigrations().Any())
        {
            var contextName = dbContext.GetType().Name;
            var message =
                $"No EF Core migrations are registered for {contextName}. " +
                "Auto-migration cannot create the database schema for the active provider. " +
                "Generate provider-specific migrations before enabling startup migrations " +
                "(see the module README).";
            logger.LogNoMigrationsRegistered(contextName);
            throw new InvalidOperationException(message);
        }
    }

    private static async Task ApplyPendingAsync(DbContext dbContext, ILogger logger, CancellationToken cancellationToken)
    {
        var startTime = Stopwatch.GetTimestamp();
        await dbContext.Database.MigrateAsync(cancellationToken);

        var elapsedTime = Stopwatch.GetElapsedTime(startTime);
        logger.LogDbContextMigrated(dbContext.GetType().Name, elapsedTime.TotalMilliseconds);
    }

    // A startup timeout cancels the token too, but the application is then not stopping: that is a failure.
    private static bool IsHostStopping(IServiceProvider provider, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested
        && provider.GetService<IHostApplicationLifetime>() is not { ApplicationStopping.IsCancellationRequested: false };

    private static async Task LogFailureAsync(DbContext dbContext, ILogger logger, Exception exception)
    {
        var contextType = dbContext.GetType();
        var assemblyName = contextType.Assembly.GetName().Name;
        var firstPending = await FirstPendingMigrationAsync(dbContext);
        logger.LogDbContextMigrationFailed(exception, contextType.Name, assemblyName, firstPending);
    }

    // EF Core does not say which migration it was applying. The first one still pending is only a starting point: on
    // PostgreSQL another host may have applied some in the meantime.
    private static async Task<string> FirstPendingMigrationAsync(DbContext dbContext)
    {
        try
        {
            using var timeout = new CancellationTokenSource(_pendingLookupTimeout);
            var pending = await dbContext.Database.GetPendingMigrationsAsync(timeout.Token);
            return pending.FirstOrDefault() ?? "(none is pending any more)";
        }
        catch (Exception)
        {
            return "(unknown: the migrations history could not be read)";
        }
    }
}
