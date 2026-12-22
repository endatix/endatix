using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Data.Repositories;

/// <summary>Works out and writes the numbers a form's unnumbered versions keep. <see cref="DefinitionOrdinals"/> picks the versions.</summary>
internal static class DefinitionNumbering
{
    // Keeps each write under the 5,000 row locks where SQL Server tries to lock the whole table.
    internal const int ROWS_PER_STATEMENT = 2_000;

    internal sealed record Version(long Id, DateTime CreatedAt, long? Number);

    internal readonly record struct Assignment(long Id, long Number);

    /// <summary>The number each unnumbered version shows: the highest number before it in (creation time, ID) order, plus its
    /// position since. A version with no number free before the next stored one goes after the form's highest instead.</summary>
    internal static List<Assignment> Assign(IEnumerable<Version> versions)
    {
        var ordered = versions.OrderBy(v => v.CreatedAt).ThenBy(v => v.Id).ToList();
        var shown = ShownNumbers(ordered);
        var lowestAhead = LowestStoredAhead(ordered);
        var unnumbered = Enumerable.Range(0, ordered.Count).Where(i => ordered[i].Number is null).ToLookup(i => shown[i] < lowestAhead[i]);
        var assigned = unnumbered[true].Select(i => new Assignment(ordered[i].Id, shown[i])).ToList();
        var highest = ordered.Select(v => v.Number ?? 0).Concat(assigned.Select(a => a.Number)).DefaultIfEmpty().Max();
        assigned.AddRange(unnumbered[false].Select((i, extra) => new Assignment(ordered[i].Id, highest + extra + 1)));
        return assigned;
    }

    /// <summary>Stores the numbers on rows that still have none. Raw SQL, because EF never updates a stored number.</summary>
    internal static async Task StoreAsync(AppDbContext db, IEnumerable<Assignment> assignments, CancellationToken ct)
    {
        foreach (var chunk in assignments.Chunk(ROWS_PER_STATEMENT))
        {
            var written = await db.Database.ExecuteSqlInterpolatedAsync(db.Database.IsSqlServer() ? SqlServerUpdate(chunk) : PostgreSqlUpdate(chunk), ct);
            if (written != chunk.Length)
            {
                throw new InvalidOperationException("A version was numbered or removed while its form was locked.");
            }
        }
    }

    // One JSON parameter: a parameter per value took seconds to compile. The key seek never locks another form's rows.
    private static FormattableString SqlServerUpdate(Assignment[] chunk) => $"""
        UPDATE d SET Number=v.Number
        FROM OPENJSON({JsonSerializer.Serialize(chunk)}) WITH (Id bigint, Number bigint) v
        JOIN FormDefinitions d WITH (FORCESEEK, INDEX(PK_FormDefinitions)) ON d.Id=v.Id WHERE d.Number IS NULL
        """;

    private static FormattableString PostgreSqlUpdate(Assignment[] chunk) => $"""
        UPDATE "FormDefinitions" d SET "Number"=v."Number"
        FROM unnest({chunk.Select(a => a.Id).ToArray()}, {chunk.Select(a => a.Number).ToArray()}) AS v("Id", "Number")
        WHERE d."Id"=v."Id" AND d."Number" IS NULL
        """;

    // As DefinitionOrdinals.ActiveAsync counts a live version's number.
    private static long[] ShownNumbers(List<Version> ordered)
    {
        var shown = new long[ordered.Count];
        long highestBefore = 0;
        long position = 0;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].Number is null)
            {
                shown[i] = highestBefore + ++position;
            }
            else if (ordered[i].Number > highestBefore)
            {
                (highestBefore, position) = (ordered[i].Number!.Value, 0);
            }
        }
        return shown;
    }

    private static long[] LowestStoredAhead(List<Version> ordered)
    {
        var lowest = new long[ordered.Count];
        var ahead = long.MaxValue;
        for (var i = ordered.Count - 1; i >= 0; i--)
        {
            ahead = Math.Min(ahead, ordered[i].Number ?? long.MaxValue);
            lowest[i] = ahead;
        }
        return lowest;
    }
}
