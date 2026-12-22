using Endatix.Framework.Logging;
using Endatix.Infrastructure.Data.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Data;

/// <summary>
/// A hosted service that applies database migrations at application startup. A migration that fails stops the host.
/// </summary>
public class DatabaseMigrationService : IHostedService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<DatabaseMigrationService> _logger;
    private readonly DataOptions _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseMigrationService"/> class.
    /// </summary>
    /// <param name="serviceProvider">The service provider.</param>
    /// <param name="options">The data options.</param>
    /// <param name="logger">The logger.</param>
    public DatabaseMigrationService(
        IServiceProvider serviceProvider,
        IOptions<DataOptions> options,
        ILogger<DatabaseMigrationService> logger)
    {
        _serviceProvider = serviceProvider;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// Called when the application host is ready to start the service.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.EnableAutoMigrations)
        {
            _logger.LogAutoMigrationsDisabled();
            return;
        }

        try
        {
            await _serviceProvider.ApplyDbMigrationsAsync(_logger, cancellationToken);
        }
        catch (Exception) when (IsApplicationStopping())
        {
            _logger.LogOperationSkipped(MigrationOperations.ApplyDbMigrations, "the application is stopping");
        }
    }

    // Not the start's token: a startup timeout cancels that one too, and must still stop the host.
    private bool IsApplicationStopping() =>
        _serviceProvider.GetService<IHostApplicationLifetime>()?.ApplicationStopping.IsCancellationRequested == true;

    /// <summary>
    /// Called when the application host is performing a graceful shutdown.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
