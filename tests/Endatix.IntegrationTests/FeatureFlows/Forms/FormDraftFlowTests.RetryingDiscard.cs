using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData("none")]
    [InlineData("rollback")]
    [InlineData("committed")]
    public async Task Retrying_discard_preserves_one_committed_history_step(string fault)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await EditDraftAsync(editor, form);
        var probe = new DiscardCommitFault(fault);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.ConfigureDbContext<AppDbContext>((_, options) => EnableRetries(options).AddInterceptors(probe))));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var token = await LiveTargetAsync(client, form);
        using var wrongTarget = DiscardRequest(form, new string('0', 64));
        using var staleLive = await client.SendAsync(wrongTarget, Cancellation);
        Assert.Equal(HttpStatusCode.PreconditionFailed, staleLive.StatusCode);
        Assert.Equal("\"2\"", staleLive.Headers.ETag!.Tag);
        using var discard = DiscardRequest(form, token);
        using var saved = await client.SendAsync(discard, Cancellation);
        Assert.Equal(fault == "committed" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(fault == "rollback" ? 2 : 1, probe.Attempts.Count);
        Assert.Equal(probe.Attempts.Count, probe.Attempts.Distinct().Count());
        using var stale = DiscardRequest(form, token);
        using var refused = await client.SendAsync(stale, Cancellation);
        Assert.Equal(HttpStatusCode.PreconditionFailed, refused.StatusCode);
        Assert.Equal("\"3\"", refused.Headers.ETag!.Tag);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(db.Database.CreateExecutionStrategy().RetriesOnFailure);
        var rows = db.FormDraftOperations.Where(o => o.FormId == FormId(form));
        Assert.Equal(3, await rows.CountAsync(Cancellation));
        var head = await db.FormDrafts.SingleAsync(d => d.FormId == FormId(form), Cancellation);
        Assert.Equal("Live", JsonSerializer.Deserialize<JsonElement>(head.JsonData).GetProperty("title").GetString());
        Assert.Equal(1, await rows.CountAsync(o => o.Reason == DraftSnapshotReasons.DISCARD, Cancellation));
    }

    [Fact]
    public async Task Retrying_discard_keeps_version_zero_preconditions()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.ConfigureDbContext<AppDbContext>((_, options) => EnableRetries(options))));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var diff = await client.GetFromJsonAsync<JsonElement>(form + DIFF, Cancellation);
        client.DefaultRequestHeaders.IfMatch.ParseAdd("\"0\"");
        client.DefaultRequestHeaders.Add("If-Live-Target", diff.GetProperty("liveTargetToken").GetString());
        using var saved = await client.DeleteAsync(form + "/draft", Cancellation);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("\"2\"", saved.Headers.ETag!.Tag);
    }

    private DbContextOptionsBuilder EnableRetries(DbContextOptionsBuilder options) =>
        fixture.Provider == TestDatabaseProvider.SqlServer
            ? options.UseSqlServer(sql => sql.EnableRetryOnFailure())
            : options.UseNpgsql(pg => pg.EnableRetryOnFailure());

    private sealed class DiscardCommitFault(string fault) : DbCommandInterceptor, IDbTransactionInterceptor
    {
        public List<Guid> Attempts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } db && !Attempts.Contains(db.ContextId.InstanceId) &&
                db.ChangeTracker.Entries<FormDraftOperation>().Any(e => e.State == EntityState.Unchanged && e.Entity.Reason == DraftSnapshotReasons.DISCARD))
            {
                Attempts.Add(db.ContextId.InstanceId);
                if (fault == "rollback" && Attempts.Count == 1)
                {
                    throw new TimeoutException("Lost connection after saving history, before committing.");
                }
            }
            return ValueTask.FromResult(result);
        }

        public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (fault == "committed" && eventData.Context is { } db && Attempts.Contains(db.ContextId.InstanceId))
            {
                throw new TimeoutException("After database commit.");
            }
            return Task.CompletedTask;
        }
    }
}
