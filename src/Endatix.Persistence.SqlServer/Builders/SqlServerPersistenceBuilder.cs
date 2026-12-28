using System.Reflection;
using Ardalis.Specification;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Infrastructure.Data.Querying;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;
using Endatix.Persistence.SqlServer.Locking;
using Endatix.Persistence.SqlServer.Options;
using Endatix.Persistence.SqlServer.Querying;
using Endatix.Persistence.SqlServer.Repositories;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Endatix.Persistence.SqlServer.Builders;

/// <summary>
/// Builder for configuring SQL Server persistence.
/// </summary>
public class SqlServerPersistenceBuilder
{
    internal const string ISOLATION_LEVEL_RESET_SWITCH = "Switch.Microsoft.Data.SqlClient.EnableTransactionIsolationLevelReset";

    private readonly ILogger? _logger;

    // Resolves the connection string the active DbContext uses, so the outbox claim store polls the SAME
    // database the app writes outbox rows to. Defaults to ConnectionStrings:DefaultConnection (the
    // UseDefault path); Configure&lt;TContext&gt; overrides it with the supplied SqlServerOptions.ConnectionString.
    private Func<IServiceProvider, string?> _connectionStringResolver =
        sp => sp.GetService<IConfiguration>()?.GetConnectionString("DefaultConnection");

    /// <summary>
    /// Initializes a new instance of the SqlServerPersistenceBuilder class.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="loggerFactory">The optional logger factory.</param>
    public SqlServerPersistenceBuilder(IServiceCollection services, ILoggerFactory? loggerFactory = null)
    {
        Services = services;
        _logger = loggerFactory?.CreateLogger("Endatix.Setup");
        ResetIsolationLevelOfPooledConnections();
    }

    /// <summary>
    /// Gets the service collection.
    /// </summary>
    public IServiceCollection Services { get; }

    /// <summary>
    /// Configures the SQL Server persistence with default settings from DataOptions.
    /// </summary>
    /// <typeparam name="TContext">The DB context type.</typeparam>
    /// <returns>The builder for chaining.</returns>
    public SqlServerPersistenceBuilder UseDefault<TContext>()
        where TContext : DbContext
    {
        Services.AddDbContext<TContext>((serviceProvider, options) =>
        {
            var configuration = serviceProvider.GetService<IConfiguration>();
            var connectionString = configuration?.GetConnectionString("DefaultConnection");

            if (string.IsNullOrEmpty(connectionString))
            {
                throw new InvalidOperationException("DefaultConnection string is not configured in the application configuration.");
            }

            options.UseSqlServer(connectionString, sqlOptions =>
            {
                sqlOptions.MigrationsAssembly(Assembly.GetExecutingAssembly().GetName().Name);
                sqlOptions.UseCompatibilityLevel(170); // SQL Server 2025
            });
            options.ReplaceService<IModelCustomizer, SqlServerEndatixModelCustomizer>();
        });

        LogSetupInfo($"Persistence for {typeof(TContext).Name} configured successfully");
        return this;
    }

    /// <summary>
    /// Configures the SQL Server persistence with custom options.
    /// </summary>
    /// <typeparam name="TContext">The DB context type.</typeparam>
    /// <param name="options">The custom options configuration action.</param>
    /// <returns>The builder for chaining.</returns>
    public SqlServerPersistenceBuilder Configure<TContext>(Action<SqlServerOptions> options)
        where TContext : DbContext
    {
        var sqlServerOptions = new SqlServerOptions();
        options(sqlServerOptions);

        // Point the outbox claim store at the same connection string this DbContext uses (not DefaultConnection).
        _connectionStringResolver = _ => sqlServerOptions.ConnectionString;

        Services.AddDbContext<TContext>((serviceProvider, dbContextOptions) =>
        {
            dbContextOptions.UseSqlServer(sqlServerOptions.ConnectionString, sqlOptions =>
            {
                sqlOptions.MigrationsAssembly(sqlServerOptions.MigrationsAssembly ?? Assembly.GetExecutingAssembly().GetName().Name);
                sqlOptions.UseCompatibilityLevel(170); // SQL Server 2025

                if (sqlServerOptions.CommandTimeout.HasValue)
                {
                    sqlOptions.CommandTimeout(sqlServerOptions.CommandTimeout.Value);
                }
            });

            if (sqlServerOptions.EnableSensitiveDataLogging)
            {
                dbContextOptions.EnableSensitiveDataLogging();
            }

            if (sqlServerOptions.EnableDetailedErrors)
            {
                dbContextOptions.EnableDetailedErrors();
            }

            dbContextOptions.ReplaceService<IModelCustomizer, SqlServerEndatixModelCustomizer>();
        });

        LogSetupInfo($"Persistence for {typeof(TContext).Name} configured successfully");
        return this;
    }

    /// <summary>
    /// Registers SQL Server-specific repositories.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public SqlServerPersistenceBuilder AddDbSpecificRepositories()
    {
        Services.AddScoped<IRelationalSubstringLikeFilter, SqlServerSubstringLikeFilter>();
        Services.AddScoped<IRelationalJsonObjectKeyFilter, SqlServerJsonObjectKeyFilter>();
        Services.TryAddSingleton<IModuleDbContextProviderOptions, SqlServerModuleDbContextProviderOptions>();
        Services.AddScoped<IRelationalSubmitterProfileFilter, SqlServerSubmitterProfileFilter>();
        Services.AddScoped<IEvaluator, SubmitterProfileFilterEvaluator>();
        Services.AddScoped<ISubmissionExportRepository, SubmissionExportRepository>();
        Services.AddScoped<IStorageStatsRepository, StorageStatsRepository>();
        Services.TryAddSingleton<ITransactionLock, SqlServerTransactionLock>();

        // The engine's raw-ADO.NET outbox claim store. Builds an unopened connection from the SAME
        // connection string the DbContext uses (DefaultConnection by default, or the Configure<TContext>
        // override), so the relay polls the right database and shares the SqlClient provider pool.
        var connectionStringResolver = _connectionStringResolver;
        Services.AddSqlOutboxClaimStore(
            OutboxSqlDialect.SqlServer,
            sp => new SqlConnection(connectionStringResolver(sp)),
            OutboxSchema.DefaultTable);

        // Register the in-process relay once per service collection (AddSqlServerPersistence is
        // invoked per DbContext; the relay is a singleton hosted loop).
        Services.AddEndatixOutboxRelay();

        return this;
    }

    /// <summary>
    /// SQL Server keeps a transaction's isolation level on the session, and the pool hands the session on with it: after a
    /// serializable read, a plain read of the next request takes locks and waits for writers. SqlClient resets the level only
    /// when this switch is on. The switch applies to the whole process, so to every SqlClient connection of the host. SqlClient
    /// reads it once, the first time it reuses a connection whose level a transaction changed; a value set after that is
    /// ignored without an error. A value the host has set itself is kept.
    /// </summary>
    private void ResetIsolationLevelOfPooledConnections()
    {
        if (!AppContext.TryGetSwitch(ISOLATION_LEVEL_RESET_SWITCH, out var isOn))
        {
            AppContext.SetSwitch(ISOLATION_LEVEL_RESET_SWITCH, true);
        }
        else if (!isOn)
        {
            LogSetupInfo($"{ISOLATION_LEVEL_RESET_SWITCH} stays off, as the host set it");
        }
    }

    private void LogSetupInfo(string message)
    {
        if (_logger?.IsEnabled(LogLevel.Debug) == true)
        {
            _logger.LogDebug(" ❯ {Category}: {Message} ✔️", "💿 Database Setup", message);
        }
    }
}