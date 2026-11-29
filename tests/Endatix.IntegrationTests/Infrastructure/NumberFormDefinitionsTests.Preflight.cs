using System.Data.Common;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.IntegrationTests;

public sealed partial class NumberFormDefinitionsTests
{
    private static async Task<(List<long?> Conflicts, List<long?> HiddenNumbers)> PreflightAsync(AppDbContext db)
    {
        await db.Database.OpenConnectionAsync(Ct);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "definition-number-preflight.sql");
            command.CommandText = await File.ReadAllTextAsync(fixture, Ct);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            var conflicts = await ReadPreflightColumnAsync(reader, "DefinitionId");
            Assert.True(await reader.NextResultAsync(Ct));
            return (conflicts, await ReadPreflightColumnAsync(reader, "ReservedNumber"));
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task<List<long?>> ReadPreflightColumnAsync(DbDataReader reader, string column)
    {
        var values = new List<long?>();
        while (await reader.ReadAsync(Ct))
        {
            var row = Enumerable.Range(0, reader.FieldCount).ToDictionary(reader.GetName,
                i => reader.IsDBNull(i) ? null : reader.GetValue(i));
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(row));
            var ordinal = reader.GetOrdinal(column);
            values.Add(reader.IsDBNull(ordinal) ? null : reader.GetInt64(ordinal));
        }
        return values;
    }
}
