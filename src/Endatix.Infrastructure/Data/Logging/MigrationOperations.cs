namespace Endatix.Infrastructure.Data.Logging;

/// <summary>
/// Stable operation names for migration observability.
/// </summary>
internal static class MigrationOperations
{
    public const string ApplyDbMigrations = nameof(ApplyDbMigrations);

    public const string CreateFirstDataProtectionKey = nameof(CreateFirstDataProtectionKey);
}
