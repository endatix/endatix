using System.Security.Cryptography;
using System.Text;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class CheckOnlyMigrationTests
{
    [Theory]
    [Trait("DbSpecific", "SqlServer")]
    [InlineData(MigrationsSqlGenerationOptions.Default)]
    [InlineData(MigrationsSqlGenerationOptions.Idempotent)]
    public async Task CheckOnly_deploy_script_upgrades_previous_rows_and_installs_the_check_guards(MigrationsSqlGenerationOptions options)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = await OwnDatabaseWebHost.StartAsync(autoMigrate: false);
        var form = await CreateFormAsync(host, ct);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var previous = db.Database.GetMigrations().Single(m => m.EndsWith("_AddFormPublications", StringComparison.Ordinal));
        var target = db.Database.GetMigrations().Single(m => m.EndsWith("_CheckOnlyFormPublications", StringComparison.Ordinal));
        var migrator = db.GetService<IMigrator>();
        var history = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        await migrator.MigrateAsync(previous, ct);
        await AssertHistoryAtAsync(db, (previous, history), ct);
        await InsertPreviousRowAsync(db, form, ct);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO FormPublications (Id, FormId, TenantId, DraftVersion, JsonData, ContentHash, RequestedBy_Kind,
                AcknowledgedFindings, RequestedAt, CreatedAt, Status, IsDeleted)
            SELECT 124, FormId, TenantId, DraftVersion, JsonData, ContentHash, RequestedBy_Kind,
                AcknowledgedFindings, RequestedAt, CreatedAt, 'queued', IsDeleted FROM FormPublications WHERE Id=123
            """, ct);

        // Act
        var script = migrator.GenerateScript(previous, target, options);
        await ExecuteDeployBatchAsync(db, script, ct);
        if (options == MigrationsSqlGenerationOptions.Idempotent)
        {
            await ExecuteDeployBatchAsync(db, script, ct);
        }

        // Assert
        await AssertHistoryAtAsync(db, (target, history), ct);
        await AssertHistoricalRowsAsync(db, form, ct);
        await AssertPublicationIndexesAsync(db, ct);
        await AssertTrustedCheckAsync(db, ct);
    }

    private static async Task AssertHistoricalRowsAsync(AppDbContext db, long form, CancellationToken ct)
    {
        var rows = await db.FormPublications.OrderBy(row => row.Id)
            .Select(row => new { row.Id, row.FormId, row.Mode, row.Status, row.BaselineToken, row.FindingsJson, row.CompletedAt })
            .ToListAsync(ct);
        Assert.Equal(2, rows.Count);
        var published = rows[0];
        Assert.Equal((123L, form, "publish", "refused"), (published.Id, published.FormId, published.Mode, published.Status));
        Assert.Null(published.BaselineToken);
        var findings = System.Text.Json.JsonSerializer.Deserialize<Endatix.Core.UseCases.FormDrafts.FormCheckReport>(published.FindingsJson!);
        Assert.Equal("old-key", Assert.Single(findings!.Findings).Key);
        var queued = rows[1];
        Assert.Equal((124L, form, "publish", "queued"), (queued.Id, queued.FormId, queued.Mode, queued.Status));
        Assert.Null(queued.CompletedAt);
    }

    private static async Task AssertTrustedCheckAsync(AppDbContext db, CancellationToken ct)
    {
        var trusted = await db.Database.SqlQueryRaw<string>("""
            SELECT name AS Value FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('FormPublications')
                AND is_disabled=0 AND is_not_trusted=0
            """).ToListAsync(ct);
        Assert.Contains("CK_FormPublications_CheckStage", trusted);
        await AssertCannotCommitCheckAsync(db, ct);
    }

    private static async Task ExecuteDeployBatchAsync(AppDbContext db, string script, CancellationToken ct)
    {
        // The CLI writes UTF-8 with a BOM. Keep the digest comparable to the deployment file.
        var hash = SHA256.HashData([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(script)]);
        TestContext.Current.TestOutputHelper!.WriteLine($"EF deploy script SHA-256: {Convert.ToHexStringLower(hash)}");
        var delimiter = Environment.NewLine + "GO";
        var text = script.TrimEnd();
        Assert.EndsWith(delimiter, text);
        // GO is a client terminator; send all generated SQL before it as ONE server batch.
        await db.Database.ExecuteSqlRawAsync(text[..^delimiter.Length], ct);
    }

    private static async Task AssertPublicationIndexesAsync(AppDbContext db, CancellationToken ct)
    {
        var indexes = await db.Database.SqlQueryRaw<PublicationIndex>("""
            SELECT i.name AS Name, i.is_unique AS IsUnique, i.filter_definition AS Predicate,
                STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal) AS KeyColumns
            FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
            JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
            WHERE i.object_id=OBJECT_ID('FormPublications') AND i.has_filter=1 AND i.is_disabled=0
            GROUP BY i.name, i.is_unique, i.filter_definition
            """).ToListAsync(ct);
        Assert.Equal(2, indexes.Count);
        var checks = Assert.Single(indexes, i => i.Name == "IX_FormPublications_CheckObservation");
        Assert.False(checks.IsUnique);
        Assert.Equal("TenantId,FormId,DraftVersion,BaselineToken,CheckAttempt", checks.KeyColumns);
        Assert.Equal("([Mode]='check')", checks.Predicate);
        var slot = Assert.Single(indexes, i => i.Name == "IX_FormPublications_Unfinished");
        Assert.True(slot.IsUnique);
        Assert.Equal("TenantId,FormId", slot.KeyColumns);
        Assert.Equal("([CompletedAt] IS NULL AND [Mode]='publish')", slot.Predicate);
    }

    private sealed record PublicationIndex(string Name, bool IsUnique, string Predicate, string KeyColumns);
}
