namespace Endatix.IntegrationTests.Shared;

/// <summary>
/// The test process's database container, started once for every fixture. A failed start is not retried: every later
/// caller rethrows its error, which says why the container stopped, instead of starting another container under the
/// same name. A caller asking for other settings than the start used fails, but only once the start has succeeded, so
/// a failed start is reported as it is.
/// </summary>
/// <param name="start">Starts the container and returns its server; called once.</param>
internal sealed class DatabaseContainerStart(Func<IntegrationDatabaseSettings, Task<TestDatabaseServer>> start)
{
    private readonly Lock _gate = new();
    private Task<StartedDatabase>? _started;

    /// <summary>
    /// The started container's server. The start runs on no caller's token, like the template: one caller's
    /// cancellation would otherwise fail every later fixture. A cancelled caller stops waiting; the start goes on.
    /// </summary>
    public async Task<TestDatabaseServer> ServerAsync(
        IntegrationDatabaseSettings settings,
        CancellationToken cancellationToken)
    {
        Task<StartedDatabase> started;
        lock (_gate)
        {
            started = _started ??= StartAsync(settings);
        }

        var database = await started.WaitAsync(cancellationToken);
        EnsureSettingsMatch(settings, database.Settings);
        return database.Server;
    }

    private async Task<StartedDatabase> StartAsync(IntegrationDatabaseSettings settings) =>
        new(await start(settings), settings);

    private static void EnsureSettingsMatch(IntegrationDatabaseSettings requested, IntegrationDatabaseSettings active)
    {
        if (requested.Provider != active.Provider)
        {
            throw new InvalidOperationException(
                $"Cannot acquire {requested.Provider} database: this test process already started {active.Provider}.");
        }

        if (!ImageOverridesMatch(requested.PostgreSqlImage, active.PostgreSqlImage))
        {
            throw new InvalidOperationException(
                $"PostgreSQL image override conflict: requested '{FormatImageOverride(requested.PostgreSqlImage)}' but active session uses '{FormatImageOverride(active.PostgreSqlImage)}'.");
        }

        if (!ImageOverridesMatch(requested.SqlServerImage, active.SqlServerImage))
        {
            throw new InvalidOperationException(
                $"SQL Server image override conflict: requested '{FormatImageOverride(requested.SqlServerImage)}' but active session uses '{FormatImageOverride(active.SqlServerImage)}'.");
        }

        if (requested.ContainerSettings != active.ContainerSettings)
        {
            throw new InvalidOperationException(
                $"Container settings conflict: requested ReuseContainers={requested.ContainerSettings.ReuseContainers} but active session uses ReuseContainers={active.ContainerSettings.ReuseContainers}.");
        }
    }

    private static bool ImageOverridesMatch(string? requested, string? active) =>
        string.Equals(
            EndatixTestcontainers.NormalizeImageOverride(requested),
            EndatixTestcontainers.NormalizeImageOverride(active),
            StringComparison.Ordinal);

    private static string FormatImageOverride(string? image) =>
        EndatixTestcontainers.NormalizeImageOverride(image) ?? "(default)";

    private sealed record StartedDatabase(TestDatabaseServer Server, IntegrationDatabaseSettings Settings);
}
