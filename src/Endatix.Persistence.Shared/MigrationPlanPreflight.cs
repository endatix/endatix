using System.Reflection;
using Endatix.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;

namespace Endatix.Persistence;

internal interface IGuardedDowngrade
{
    string DowngradeCheck { get; }
}

internal interface IGuardedPublicationMigration : IGuardedDowngrade
{
    string UpgradeCheck { get; }
    string ScriptStartCheck(string needsSource);
}

// EF commits individual migrations. Check the actual plan before an unrelated migration can commit,
// and put the same check at the beginning of a deployment script (without opening a database).
internal sealed class MigrationPlanPreflight<T>(DbContext db, ISqlGenerationHelper dialect, IMigrationsAssembly assembly)
    where T : Migration, IGuardedPublicationMigration, new()
{
    private List<string>? _scriptChecks;
    private bool _idempotentScript;
    private readonly T _processing = new();
    private static readonly string _migrationId = typeof(T).GetCustomAttribute<MigrationAttribute>()!.Id;

    internal void Check((IEnumerable<string> History, string? Target) from, IReadOnlyList<Migration> applied, IReadOnlyList<Migration> reverted)
    {
        if (db is AppIdentityDbContext)
        {
            foreach (var migration in reverted)
            {
                _ = migration.DownOperations;
            }
            return;
        }
        CheckProcessing(from, applied, reverted);
        foreach (var migration in reverted.OfType<IGuardedDowngrade>())
        {
            CheckOrCollect(migration.DowngradeCheck);
        }
    }

    private void CheckProcessing((IEnumerable<string> History, string? Target) from, IReadOnlyList<Migration> applied, IReadOnlyList<Migration> reverted)
    {
        var assumesInstalled = from.History.Contains(_migrationId, StringComparer.Ordinal);
        if (assumesInstalled && _scriptChecks is not null)
        {
            CheckOrCollect(_processing.ScriptStartCheck(NeedsSource(reverted)));
        }
        if (assumesInstalled || applied.Any(m => m is T))
        {
            CheckOrCollect(_processing.UpgradeCheck);
        }
        if (!reverted.Any(m => m is T) && CheckHistoricalRollback(from.Target, reverted.Count))
        {
            CheckOrCollect(_processing.DowngradeCheck);
        }
    }

    private string NeedsSource(IReadOnlyList<Migration> reverted)
    {
        if (!_idempotentScript || !reverted.Any(m => m is T))
        {
            return "1=1";
        }
        // After an idempotent rollback, the source ID is legitimately gone only if there is no
        // reversion left to perform. Use the actual plan IDs, not a timestamp in shared history.
        var ids = reverted.Select(m => m.GetType().GetCustomAttribute<MigrationAttribute>()!.Id)
            .Select(id => "'" + id.Replace("'", "''", StringComparison.Ordinal) + "'");
        var history = dialect.DelimitIdentifier(HistoryRepository.DefaultTableName);
        var idColumn = dialect.DelimitIdentifier(nameof(HistoryRow.MigrationId));
        return $"EXISTS (SELECT 1 FROM {history} WHERE {idColumn} IN ({string.Join(",", ids)}))";
    }

    private bool CheckHistoricalRollback(string? target, int reverting)
    {
        // EF cannot put withdrawn migration IDs into its revert list. A target below the squash
        // may therefore look like a no-op even when a legacy database has all three stages.
        if (target is null || (reverting == 0 && _scriptChecks is not null))
        {
            return false;
        }
        return target == Migration.InitialDatabase || string.CompareOrdinal(assembly.GetMigrationId(target), _migrationId) < 0;
    }

    private void CheckOrCollect(string check)
    {
        if (_scriptChecks is not null)
        {
            _scriptChecks.Add(check);
        }
        else if (db.Database.CurrentTransaction is not null)
        {
            // Npgsql also inspects the plan after commit to decide whether to reload its types.
            db.Database.ExecuteSqlRaw(check);
        }
    }

    internal string Script(Func<string> generate, MigrationsSqlGenerationOptions options)
    {
        _scriptChecks = [];
        _idempotentScript = options.HasFlag(MigrationsSqlGenerationOptions.Idempotent);
        try
        {
            var script = generate();
            var separator = Environment.NewLine + dialect.BatchTerminator + Environment.NewLine;
            return string.Join(separator, _scriptChecks.Append(script));
        }
        finally
        {
            _scriptChecks = null;
            _idempotentScript = false;
        }
    }
}
