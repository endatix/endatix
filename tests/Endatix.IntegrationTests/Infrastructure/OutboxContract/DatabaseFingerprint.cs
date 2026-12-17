using System.Data.Common;
using System.Globalization;
using Endatix.IntegrationTests.Infrastructure.Jobs;

namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

/// <summary>
/// Every row of every table a handler can write, so two fingerprints show which rows changed between them. The jobs
/// schema is left out, since the job runner writes it on every attempt; only what a job was enqueued with is kept, as
/// the "jobs enqueued" table, so a follow-up job a handler enqueues counts as its work. Times are left out too: a second
/// run may write a row again with the same data and a new time, which is the same data change, not a second one.
/// </summary>
internal sealed class DatabaseFingerprint
{
    private const int SHOWN_LENGTH = 300;

    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _tables;

    private DatabaseFingerprint(IReadOnlyDictionary<string, IReadOnlyList<string>> tables) => _tables = tables;

    public static async Task<DatabaseFingerprint> TakeAsync(JobsTestDatabase database, IReadOnlySet<string> ignoredTables, CancellationToken cancellationToken)
    {
        var tables = await database.QueryAsync(
            """
            SELECT table_schema, table_name FROM information_schema.tables
            WHERE table_type = 'BASE TABLE' AND table_schema NOT IN ('jobs', 'information_schema', 'pg_catalog', 'sys')
            """,
            reader => $"\"{reader.GetString(0)}\".\"{reader.GetString(1)}\"",
            cancellationToken);
        Dictionary<string, IReadOnlyList<string>> rows = new(StringComparer.Ordinal);
        foreach (var table in tables.Where(table => !ignoredTables.Contains(table)))
        {
            var tableRows = await database.QueryAsync($"SELECT * FROM {table}", RowText, cancellationToken);
            tableRows.Sort(StringComparer.Ordinal);
            rows[table] = tableRows;
        }

        var enqueued = await database.QueryAsync(
            """SELECT "JobType", "TenantId", "PayloadJson", "DedupKey" FROM jobs."BackgroundJobs" """, RowText, cancellationToken);
        enqueued.Sort(StringComparer.Ordinal);
        rows["jobs enqueued"] = enqueued;

        return new DatabaseFingerprint(rows);
    }

    /// <summary>Each table whose rows differ between this fingerprint and <paramref name="later"/>, with a row that differs.</summary>
    public IReadOnlyList<string> ChangedIn(DatabaseFingerprint later) =>
    [
        .. _tables.Keys.Union(later._tables.Keys)
            .Order(StringComparer.Ordinal)
            .Select(table => (Table: table, Before: _tables.GetValueOrDefault(table) ?? _empty, After: later._tables.GetValueOrDefault(table) ?? _empty))
            .Where(table => !table.Before.SequenceEqual(table.After, StringComparer.Ordinal))
            .Select(table => $"{table.Table} ({Shown("-", table.Before.Except(table.After))}{Shown(" +", table.After.Except(table.Before))})"),
    ];

    /// <summary>Each row <paramref name="later"/> lost or gained, as "table -row" or "table +row".</summary>
    public IEnumerable<string> DeltaTo(DatabaseFingerprint later) =>
        _tables.Keys.Union(later._tables.Keys).SelectMany(table =>
        {
            var before = _tables.GetValueOrDefault(table) ?? _empty;
            var after = later._tables.GetValueOrDefault(table) ?? _empty;
            return RunDelta.Without(before, after).Select(row => $"{table} -{row}")
                .Concat(RunDelta.Without(after, before).Select(row => $"{table} +{row}"));
        });

    private static readonly IReadOnlyList<string> _empty = [];

    private static string Shown(string sign, IEnumerable<string> rows) =>
        rows.FirstOrDefault() is { } row ? $"{sign}{(row.Length > SHOWN_LENGTH ? row[..SHOWN_LENGTH] : row)}" : string.Empty;

    private static string RowText(DbDataReader reader) =>
        string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(index => ValueText(reader.GetValue(index))));

    private static string ValueText(object value) => value switch
    {
        DBNull => "null",
        byte[] bytes => Convert.ToHexString(bytes),
        DateTime or DateTimeOffset => "time",
        System.Collections.IEnumerable items and not string => $"[{string.Join(',', items.Cast<object>().Select(ValueText))}]",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };
}
