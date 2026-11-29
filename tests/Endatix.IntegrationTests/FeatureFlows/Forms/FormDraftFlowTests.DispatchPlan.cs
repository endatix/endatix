using System.Data;
using System.Data.Common;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task Publication_dispatch_reads_only_the_unfinished_index_for_idle_and_mixed_pages()
    {
        var parents = await CreateDispatchParentsAsync();
        var probe = new DispatchPageCommand();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableInline(b);
            b.ConfigureTestServices(s => s.ConfigureDbContext<AppDbContext>((_, options) => options.AddInterceptors(probe)));
        });
        using var client = host.CreateClient();
        var observed = await probe.Page.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(Cancellation);
        await SeedTerminalPublicationsAsync(db, parents.Visible);
        await SeedIneligiblePublicationsAsync(db, parents);
        await RefreshPublicationStatisticsAsync(db);

        var (idleRows, idlePlan) = await ReadDispatchPlanAsync(db, observed, "idle");
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE "FormPublications" SET "CompletedAt" = NULL, "Status" = 'queued' WHERE "Id" IN (100, 101)
            """, Cancellation);
        await RefreshPublicationStatisticsAsync(db);
        var (mixedRows, mixedPlan) = await ReadDispatchPlanAsync(db, observed, "mixed");

        Assert.Equal([], idleRows);
        Assert.Equal([100L, 101L], mixedRows);
        Assert.Contains("IX_FormPublications_Dispatch", idlePlan, StringComparison.Ordinal);
        Assert.Contains("IX_FormPublications_Dispatch", mixedPlan, StringComparison.Ordinal);
    }

    private sealed record DispatchParents(long Visible, long Hidden, long OtherTenant);

    private async Task<DispatchParents> CreateDispatchParentsAsync()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var other = await world.AsAsync(TestPersona.TenantAdmin, tenantIndex: 1, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        return new(FormId(await CreateFormAsync(editor)), FormId(await CreateFormAsync(editor)), FormId(await CreateFormAsync(other)));
    }

    private static async Task SeedIneligiblePublicationsAsync(AppDbContext db, DispatchParents parents)
    {
        await db.Forms.Where(f => f.Id == parents.Hidden)
            .ExecuteUpdateAsync(update => update.SetProperty(f => f.IsDeleted, true), Cancellation);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "FormPublications" SET "FormId" = {parents.Hidden}, "Mode" = 'check',
                "CompletedAt" = NULL, "Status" = 'queued' WHERE "Id" <= 60;
            UPDATE "FormPublications" SET "FormId" = {parents.OtherTenant},
                "CompletedAt" = NULL, "Status" = 'queued' WHERE "Id" = 61;
            """, Cancellation);
    }

    private static async Task SeedTerminalPublicationsAsync(AppDbContext db, long formId)
    {
        var form = await db.Forms.Include(f => f.ActiveDefinition).SingleAsync(f => f.Id == formId, Cancellation);
        var seed = new FormPublication(new(form.TenantId, form.Id, Actor.System), FormDraft.ForLegacyUpgrade(form), new("keep_all", null, []));
        seed.Fail();
        db.Add(seed);
        await db.SaveChangesAsync(Cancellation);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "FormPublications" ("Id", "FormId", "TenantId", "Status", "Mode", "DraftVersion",
                "JsonData", "ContentHash", "AcknowledgedFindings", "RequestedBy_Kind", "RequestedAt", "CompletedAt", "CreatedAt", "IsDeleted")
            SELECT ids.n, "FormId", "TenantId", "Status", CASE WHEN ids.n % 2 = 0 THEN 'publish' ELSE 'check' END,
                "DraftVersion", "JsonData", "ContentHash", "AcknowledgedFindings", "RequestedBy_Kind", "RequestedAt", "CompletedAt",
                "CreatedAt", "IsDeleted"
            FROM "FormPublications"
            CROSS JOIN (
                SELECT 1 + a.n + 10 * b.n + 100 * c.n + 1000 * d.n AS n
                FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS a(n)
                CROSS JOIN (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS b(n)
                CROSS JOIN (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS c(n)
                CROSS JOIN (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) AS d(n)
            ) AS ids WHERE "Id" = {seed.Id}
            """, Cancellation);
    }

    private static Task RefreshPublicationStatisticsAsync(AppDbContext db) =>
        db.Database.ExecuteSqlRawAsync(db.Database.IsSqlServer()
            ? "UPDATE STATISTICS FormPublications WITH FULLSCAN"
            : """ANALYZE "FormPublications" """, Cancellation);

    private static async Task<(List<long> Rows, string Plan)> ReadDispatchPlanAsync(AppDbContext db, CapturedDispatchPage page, string scenario)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandTimeout = 15;
        foreach (var input in page.Parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = input.Name;
            parameter.DbType = input.Type;
            parameter.Value = input.Value;
            command.Parameters.Add(parameter);
        }
        var sqlServer = db.Database.IsSqlServer();
        command.CommandText = sqlServer ? $"SET STATISTICS XML ON;\n{page.Sql};\nSET STATISTICS XML OFF;"
            : $"EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) {page.Sql}";
        var plan = await ExecuteDispatchPlanAsync(command, sqlServer);
        TestContext.Current.TestOutputHelper!.WriteLine($"{scenario}\n{page.Sql}\n{plan.Plan}\nRows: {JsonSerializer.Serialize(plan.Rows)}");
        return plan;
    }

    private static async Task<(List<long> Rows, string Plan)> ExecuteDispatchPlanAsync(DbCommand command, bool sqlServer)
    {
        var rows = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(Cancellation);
        if (sqlServer)
        {
            while (await reader.ReadAsync(Cancellation))
            {
                rows.Add(reader.GetInt64(0));
            }
            Assert.True(await reader.NextResultAsync(Cancellation));
        }
        Assert.True(await reader.ReadAsync(Cancellation));
        var plan = reader.GetString(0);
        await reader.DisposeAsync();
        if (!sqlServer)
        {
            command.CommandText = command.CommandText["EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) ".Length..];
            await using var page = await command.ExecuteReaderAsync(Cancellation);
            while (await page.ReadAsync(Cancellation))
            {
                rows.Add(page.GetInt64(0));
            }
        }
        return (rows, plan);
    }

    private sealed class DispatchPageCommand : DbCommandInterceptor
    {
        internal TaskCompletionSource<CapturedDispatchPage> Page { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FormPublications", StringComparison.Ordinal) &&
                command.CommandText.Contains("ORDER BY", StringComparison.Ordinal) &&
                command.CommandText.Contains("CompletedAt", StringComparison.Ordinal))
            {
                Page.TrySetResult(new(command.CommandText, command.Parameters.Cast<DbParameter>()
                    .Select(p => new DispatchParameter(p.ParameterName, p.DbType, p.Value!)).ToArray()));
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed record CapturedDispatchPage(string Sql, DispatchParameter[] Parameters);
    private sealed record DispatchParameter(string Name, DbType Type, object Value);
}
