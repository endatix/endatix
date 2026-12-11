using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Identity;

/// <summary>
/// Warns at startup when the identity and app stores are in different databases, which
/// <see cref="IdentityAppTransaction"/> refuses at request time. The host still starts: one that never changes a
/// password or locks a user needs nothing else from the app store's database.
/// </summary>
internal sealed partial class IdentityAppDatabaseStartupCheck(
    IServiceScopeFactory scopeFactory,
    ILogger<IdentityAppDatabaseStartupCheck> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var identity = scope.ServiceProvider.GetService<AppIdentityDbContext>()?.Database;
        var app = scope.ServiceProvider.GetService<AppDbContext>()?.Database;
        if (identity?.IsRelational() == true && app?.IsRelational() == true
            && !IdentityAppTransaction.InOneDatabase(identity, app))
        {
            LogDifferentDatabases(logger);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(
        Level = LogLevel.Warning,
        EventName = "IdentityAndAppInDifferentDatabases",
        Message = "The identity and app stores have different connection strings. Password changes and resets, and locking and unlocking a user, will fail: each writes the user and its outbox row in one transaction. Give both stores the same connection string.")]
    private static partial void LogDifferentDatabases(ILogger logger);
}
