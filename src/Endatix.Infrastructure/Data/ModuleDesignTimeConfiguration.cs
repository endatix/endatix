using Ardalis.GuardClauses;
using Microsoft.Extensions.Configuration;

namespace Endatix.Infrastructure.Data;

/// <summary>
/// Builds <see cref="IConfiguration"/> for EF Core design-time tooling (dotnet ef).
/// </summary>
public static class ModuleDesignTimeConfiguration
{
    /// <summary>
    /// Loads appsettings and environment variables from the current working directory (typically the startup project when using <c>--startup-project</c>).
    /// </summary>
    public static IConfiguration Build()
    {
        return new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("appsettings.Development.json", optional: true)
            .AddEnvironmentVariables()
            .Build();
    }

    /// <summary>
    /// Returns <c>ConnectionStrings:DefaultConnection</c> or throws when missing.
    /// </summary>
    public static string GetDefaultConnectionString(IConfiguration configuration) =>
        GetConnectionString(configuration, ModuleDbContextOptions.DEFAULT_CONNECTION_NAME);

    /// <summary>Resolves the module's configured connection string, including for provider-specific design-time factories.</summary>
    public static string GetConnectionString(IConfiguration configuration, string connectionStringName)
    {
        Guard.Against.Null(configuration);
        Guard.Against.NullOrWhiteSpace(connectionStringName);

        var connectionString = configuration.GetConnectionString(connectionStringName);
        Guard.Against.NullOrWhiteSpace(connectionString, message: $"ConnectionStrings:{connectionStringName} is not configured.");

        return connectionString;
    }
}
