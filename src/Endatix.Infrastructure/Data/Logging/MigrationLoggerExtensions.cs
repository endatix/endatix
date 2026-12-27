using Endatix.Framework.Logging;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Data.Logging;

/// <summary>
/// Source-generated logging for database migration startup.
/// </summary>
internal static partial class MigrationLoggerExtensions
{
    [LoggerMessage(
        EventId = EndatixEventIds.Migrations.AutoMigrationsDisabled,
        Level = LogLevel.Information,
        Message = "Automatic database migrations are disabled")]
    public static partial void LogAutoMigrationsDisabled(this ILogger logger);

    [LoggerMessage(
        EventId = EndatixEventIds.Migrations.DbContextMigrated,
        Level = LogLevel.Information,
        Message = "Database migrations applied for {DbContextName}. Took: {ElapsedMs} ms.")]
    public static partial void LogDbContextMigrated(this ILogger logger, string dbContextName, double elapsedMs);

    [LoggerMessage(
        EventId = EndatixEventIds.Migrations.DbContextNotRegistered,
        Level = LogLevel.Error,
        Message = "{DbContextName} is not registered in the service provider. Startup migrations cannot run without the DbContext registration for the active provider.")]
    public static partial void LogDbContextNotRegistered(this ILogger logger, string dbContextName);

    [LoggerMessage(
        EventId = EndatixEventIds.Migrations.NoMigrationsRegistered,
        Level = LogLevel.Error,
        Message = "No EF Core migrations are registered for {DbContextName}. Auto-migration cannot create the database schema for the active provider. Generate provider-specific migrations before enabling startup migrations (see the module README).")]
    public static partial void LogNoMigrationsRegistered(this ILogger logger, string dbContextName);

    [LoggerMessage(
        EventId = EndatixEventIds.Migrations.DB_CONTEXT_MIGRATION_FAILED,
        Level = LogLevel.Error,
        Message = "Database migrations of {DbContextName} in {AssemblyName} failed while applying pending migrations, starting at {MigrationId}")]
    public static partial void LogDbContextMigrationFailed(
        this ILogger logger,
        Exception exception,
        string dbContextName,
        string? assemblyName,
        string migrationId);
}
