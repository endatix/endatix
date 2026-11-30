namespace Endatix.Infrastructure.Data;

/// <summary>
/// Options for registering a module-owned <see cref="Microsoft.EntityFrameworkCore.DbContext"/>.
/// </summary>
public sealed class ModuleDbContextOptions
{
    internal const string DEFAULT_CONNECTION_NAME = "DefaultConnection";

    /// <summary>Name under <c>ConnectionStrings</c> used by this context and its migrations.</summary>
    public string ConnectionStringName { get; set; } = DEFAULT_CONNECTION_NAME;

    /// <summary>
    /// Database schema for module tables and the EF migrations history table.
    /// </summary>
    public string Schema { get; set; } = "dbo";

    /// <summary>
    /// Assembly containing migrations for the module context.
    /// </summary>
    public string MigrationsAssembly { get; set; } = string.Empty;

    /// <summary>
    /// Namespace prefix for PostgreSQL migrations within <see cref="MigrationsAssembly"/>.
    /// </summary>
    public string PostgreSqlMigrationsNamespace { get; set; } = string.Empty;

    /// <summary>
    /// Namespace prefix for SQL Server migrations within <see cref="MigrationsAssembly"/>.
    /// </summary>
    public string SqlServerMigrationsNamespace { get; set; } = string.Empty;
}
