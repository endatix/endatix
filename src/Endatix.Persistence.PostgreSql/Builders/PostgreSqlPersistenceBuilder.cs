using System.Reflection;
using Ardalis.Specification;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Infrastructure.Data.Querying;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;
using Endatix.Persistence.PostgreSql.Locking;
using Endatix.Persistence.PostgreSql.Options;
using Endatix.Persistence.PostgreSql.Querying;
using Endatix.Persistence.PostgreSql.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Endatix.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Endatix.Persistence.PostgreSql.Builders;

/// <summary>
/// Builder for configuring PostgreSQL persistence.
/// </summary>
public class PostgreSqlPersistenceBuilder
{
    private readonly ILogger? _logger;

    // Resolves the connection string the active DbContext uses, so the outbox claim store polls the SAME
    // database the app writes outbox rows to. Defaults to ConnectionStrings:DefaultConnection (the
    // UseDefault path); Configure&lt;TContext&gt; overrides it with the supplied PostgreSqlOptions.ConnectionString.
    private Func<IServiceProvider, string?> _connectionStringResolver =
        sp => sp.GetService<IConfiguration>()?.GetConnectionString("DefaultConnection");

    /// <summary>
    /// Initializes a new instance of the PostgreSqlPersistenceBuilder class.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="loggerFactory">The optional logger factory.</param>
    public PostgreSqlPersistenceBuilder(IServiceCollection services, ILoggerFactory? loggerFactory = null)
    {
        Services = services;
        _logger = loggerFactory?.CreateLogger("Endatix.Setup");
    }

    /// <summary>
    /// Gets the service collection.
    /// </summary>
    public IServiceCollection Services { get; }

    /// <summary>
    /// Configures the PostgreSQL persistence with default settings from DataOptions.
    /// </summary>
    /// <typeparam name="TContext">The DB context type.</typeparam>
    /// <returns>The builder for chaining.</returns>
    public PostgreSqlPersistenceBuilder UseDefault<TContext>()
        where TContext : DbContext
    {
        LogSetupInfo($"Configuring PostgreSQL persistence for {typeof(TContext).Name} with default settings");

        Services.AddDbContext<TContext>((serviceProvider, options) =>
        {
            var configuration = serviceProvider.GetService<IConfiguration>();
            var connectionString = configuration?.GetConnectionString("DefaultConnection");

            if (string.IsNullOrEmpty(connectionString))
            {
                throw new InvalidOperationException("DefaultConnection string is not configured in the application configuration.");
            }

            options.UseNpgsql(connectionString, npgsqlOptions =>
            {
                npgsqlOptions.MigrationsAssembly(Assembly.GetExecutingAssembly().GetName().Name);
            });
            options.ReplaceService<IModelCustomizer, NpgsqlEndatixModelCustomizer>();
            if (typeof(TContext) == typeof(AppIdentityDbContext))
            {
                options.ReplaceService<IMigrator, PostgreSqlIdentityMigrator>();
            }
        });

        LogSetupInfo($"PostgreSQL persistence for {typeof(TContext).Name} configured successfully");
        return this;
    }

    /// <summary>
    /// Configures the PostgreSQL persistence with custom options.
    /// </summary>
    /// <typeparam name="TContext">The DB context type.</typeparam>
    /// <param name="options">The custom options configuration action.</param>
    /// <returns>The builder for chaining.</returns>
    public PostgreSqlPersistenceBuilder Configure<TContext>(Action<PostgreSqlOptions> options)
        where TContext : DbContext
    {
        LogSetupInfo($"Configuring PostgreSQL persistence for {typeof(TContext).Name} with custom settings");

        var postgresOptions = new PostgreSqlOptions();
        options(postgresOptions);

        // Point the outbox claim store at the same connection string this DbContext uses (not DefaultConnection).
        _connectionStringResolver = _ => postgresOptions.ConnectionString;

        Services.AddDbContext<TContext>((serviceProvider, dbContextOptions) =>
        {
            dbContextOptions.UseNpgsql(postgresOptions.ConnectionString, npgsqlOptions =>
            {
                npgsqlOptions.MigrationsAssembly(postgresOptions.MigrationsAssembly ?? Assembly.GetExecutingAssembly().GetName().Name);

                if (postgresOptions.CommandTimeout.HasValue)
                {
                    npgsqlOptions.CommandTimeout(postgresOptions.CommandTimeout.Value);
                }
            });

            if (postgresOptions.EnableSensitiveDataLogging)
            {
                dbContextOptions.EnableSensitiveDataLogging();
            }

            if (postgresOptions.EnableDetailedErrors)
            {
                dbContextOptions.EnableDetailedErrors();
            }

            dbContextOptions.ReplaceService<IModelCustomizer, NpgsqlEndatixModelCustomizer>();
            if (typeof(TContext) == typeof(AppIdentityDbContext))
            {
                dbContextOptions.ReplaceService<IMigrator, PostgreSqlIdentityMigrator>();
            }
        });

        LogSetupInfo($"PostgreSQL persistence for {typeof(TContext).Name} configured successfully");
        return this;
    }

    /// <summary>
    /// Registers PostgreSQL-specific repositories.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public PostgreSqlPersistenceBuilder AddDbSpecificRepositories()
    {
        Services.AddScoped<IRelationalSubstringLikeFilter, NpgsqlSubstringLikeFilter>();
        Services.AddScoped<IRelationalJsonObjectKeyFilter, NpgsqlJsonObjectKeyFilter>();
        Services.TryAddSingleton<IModuleDbContextProviderOptions, NpgsqlModuleDbContextProviderOptions>();
        Services.AddScoped<IRelationalSubmitterProfileFilter, NpgsqlSubmitterProfileFilter>();
        Services.AddScoped<IEvaluator, SubmitterProfileFilterEvaluator>();
        Services.AddScoped<ISubmissionExportRepository, SubmissionExportRepository>();
        Services.AddScoped<IStorageStatsRepository, StorageStatsRepository>();
        Services.TryAddSingleton<ITransactionLock, PostgreSqlTransactionLock>();

        // The engine's raw-ADO.NET outbox claim store. Builds an unopened connection from the SAME
        // connection string the DbContext uses (DefaultConnection by default, or the Configure<TContext>
        // override), so the relay polls the right database and shares the Npgsql provider pool.
        var connectionStringResolver = _connectionStringResolver;
        Services.AddSqlOutboxClaimStore(
            OutboxSqlDialect.PostgreSql,
            sp => new NpgsqlConnection(connectionStringResolver(sp)),
            OutboxSchema.DefaultTable);

        // Register the in-process relay once per service collection (AddPostgreSqlPersistence is
        // invoked per DbContext; the relay is a singleton hosted loop).
        Services.AddEndatixOutboxRelay();

        return this;
    }

    private void LogSetupInfo(string message)
    {
        _logger?.LogDebug("[💿 PostgreSQL Setup] {Message}", message);
    }
}