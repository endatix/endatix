using System.Data.Common;
using System.Globalization;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;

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
        var tables = await ColumnsAsync(database, cancellationToken);
        Dictionary<string, IReadOnlyList<string>> rows = new(StringComparer.Ordinal);
        foreach (var (table, columns) in tables.Where(table => !ignoredTables.Contains(table.Key)))
        {
            var tableRows = await database.QueryAsync($"SELECT {columns} FROM {table}", RowText, cancellationToken);
            tableRows.Sort(StringComparer.Ordinal);
            rows[table] = tableRows;
        }

        var enqueued = await database.QueryAsync(
            """SELECT "JobType", "TenantId", "PayloadJson", "DedupKey" FROM jobs."BackgroundJobs" """, RowText, cancellationToken);
        enqueued.Sort(StringComparer.Ordinal);
        rows["jobs enqueued"] = enqueued;

        return new DatabaseFingerprint(rows);
    }

    /// <summary>
    /// Each table a handler can write, with the columns it is read by. A column the database numbers itself is left
    /// out: two runs number their rows differently, so the same work would read as different rows. A row deleted and
    /// written again with the same data then reads as unchanged.
    /// </summary>
    private static async Task<Dictionary<string, string>> ColumnsAsync(JobsTestDatabase database, CancellationToken cancellationToken)
    {
        var columns = await database.QueryAsync(
            $"""
             SELECT c.table_schema, c.table_name, c.column_name, {NumberedByDatabase(database.Provider)}
             FROM information_schema.columns c
             JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name
             WHERE t.table_type = 'BASE TABLE' AND c.table_schema NOT IN ('jobs', 'information_schema', 'pg_catalog', 'sys')
             ORDER BY c.table_schema, c.table_name, c.ordinal_position
             """,
            reader => (Table: $"\"{reader.GetString(0)}\".\"{reader.GetString(1)}\"", Column: $"\"{reader.GetString(2)}\"", Numbered: reader.GetInt32(3) == 1),
            cancellationToken);
        return columns
            .GroupBy(column => column.Table, StringComparer.Ordinal)
            .ToDictionary(
                table => table.Key,
                table => string.Join(", ", table.Where(column => !column.Numbered).Select(column => column.Column).DefaultIfEmpty("1")),
                StringComparer.Ordinal);
    }

    private static string NumberedByDatabase(TestDatabaseProvider provider) => provider == TestDatabaseProvider.SqlServer
        ? "ISNULL(COLUMNPROPERTY(OBJECT_ID(QUOTENAME(c.table_schema) + '.' + QUOTENAME(c.table_name)), c.column_name, 'IsIdentity'), 0)"
        : "CASE WHEN c.is_identity = 'YES' OR c.column_default LIKE 'nextval(%' THEN 1 ELSE 0 END";

    /// <summary>Each table whose rows differ between this fingerprint and <paramref name="later"/>, with a row that differs.</summary>
    public IReadOnlyList<string> ChangedIn(DatabaseFingerprint later) =>
    [
        .. _tables.Keys.Union(later._tables.Keys)
            .Order(StringComparer.Ordinal)
            .Select(table => (Table: table, Before: _tables.GetValueOrDefault(table) ?? _empty, After: later._tables.GetValueOrDefault(table) ?? _empty))
            .Where(table => !table.Before.SequenceEqual(table.After, StringComparer.Ordinal))
            .Select(table => ChangeText(table.Table, table.Before, table.After)),
    ];

    /// <summary>A changed table with one row it lost and one it gained.</summary>
    internal static string ChangeText(string table, IReadOnlyList<string> before, IReadOnlyList<string> after) =>
        $"{table} ({Shown("-", RunDelta.Without(before, after))}{Shown(" +", RunDelta.Without(after, before))})";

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
