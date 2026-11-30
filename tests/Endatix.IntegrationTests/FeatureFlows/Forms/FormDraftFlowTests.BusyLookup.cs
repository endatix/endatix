using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [Trait("DbSpecific", "SqlServer")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_busy_lookup_on_a_locked_live_form_is_bounded_and_honors_cancellation(bool cancel)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        var probe = new CanceledBusyQuery();
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnablePublication(b, true);
            b.ConfigureTestServices(s => s.ConfigureDbContext<AppDbContext>((_, options) => options.AddInterceptors(probe)));
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(client, form);
        using var first = await StartAsync(client, form);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var item = await first.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        await SaveVersionAsync(client, form, EDITED);
        client.DefaultRequestHeaders.IfMatch.Clear();
        client.DefaultRequestHeaders.IfMatch.ParseAdd("\"0\"");
        using var scope = host.Services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await holder.Database.SqlQueryRaw<bool>("SELECT is_read_committed_snapshot_on AS [Value] FROM sys.databases WHERE name=DB_NAME()").SingleAsync(Cancellation));
        await using var transaction = await holder.Database.BeginTransactionAsync(Cancellation);
        await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT Id FROM Forms WITH (XLOCK, ROWLOCK, INDEX(PK_Forms)) WHERE Id={FormId(form)}", Cancellation);
        probe.Arm();
        await VerifyWaitingStartAsync(token => client.PostAsJsonAsync(form + "/publications",
            new { partials = new { policy = "keep_all" }, acknowledgedFindings = Array.Empty<string>() }, token), (holder, cancel, probe));
        await transaction.RollbackAsync(Cancellation);
        await AssertBusyBeforeStaleAsync(client, form, item.GetProperty("id").GetString()!);
        Assert.Equal(1, await holder.FormPublications.CountAsync(p => p.FormId == FormId(form), Cancellation));
    }

    [Theory]
    [Trait("DbSpecific", "SqlServer")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CheckOnly_persisted_admission_releases_the_publication_lock_when_a_row_is_busy(bool refresh, bool cancel)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        var probe = new CanceledBusyQuery("FROM [Forms] AS");
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableInline(b);
            b.ConfigureTestServices(s => s.ConfigureDbContext<AppDbContext>((_, options) => options.AddInterceptors(probe)));
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        if (refresh)
        {
            Assert.Equal("checked", (await PollAsync(client, await StartCheckAsync(client, form))).GetProperty("status").GetString());
        }
        using var scope = host.Services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await holder.Database.SqlQueryRaw<bool>("SELECT is_read_committed_snapshot_on AS [Value] FROM sys.databases WHERE name=DB_NAME()").SingleAsync(Cancellation));
        await using var transaction = await holder.Database.BeginTransactionAsync(Cancellation);
        await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT Id FROM Forms WITH (XLOCK, ROWLOCK, INDEX(PK_Forms)) WHERE Id={FormId(form)}", Cancellation);
        probe.Arm();
        await VerifyWaitingStartAsync(token => client.PostAsJsonAsync(form + "/publications", new { mode = "check", refresh }, token),
            (holder, cancel, probe));
        var publicationLock = new TransactionLockRequest(TransactionLockScopes.FORM_PUBLICATION, form.Split('/')[^1])
        { Timeout = TimeSpan.FromSeconds(1) };
        await scope.ServiceProvider.GetRequiredService<ITransactionLock>().AcquireAsync(holder.Database, publicationLock, Cancellation);
        await transaction.RollbackAsync(Cancellation);
        using var publish = await StartAsync(client, form);
        Assert.Equal(HttpStatusCode.Accepted, publish.StatusCode);
        await VerifyFrozenCommitAsync(host.Services, await PollAsync(client, publish.Headers.Location!));
        Assert.Equal(refresh ? 1 : 0, await holder.FormPublications.CountAsync(p => p.FormId == FormId(form) && p.Mode == "check", Cancellation));
    }

    [Theory]
    [Trait("DbSpecific", "SqlServer")]
    [InlineData("parent", false)]
    [InlineData("parent", true)]
    [InlineData("receipt", false)]
    [InlineData("receipt", true)]
    public async Task Polling_a_locked_publication_is_bounded_and_honors_cancellation(string locked, bool cancel)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        var probe = new CanceledBusyQuery("INNER LOOP JOIN FormPublications p", requireTransaction: false);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnablePublication(b, true);
            b.ConfigureTestServices(s => s.ConfigureDbContext<AppDbContext>((_, options) => options.AddInterceptors(probe)));
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(client, form);
        using var admitted = await StartAsync(client, form);
        Assert.Equal(HttpStatusCode.Accepted, admitted.StatusCode);
        var location = admitted.Headers.Location!;

        using var scope = host.Services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await holder.Database.BeginTransactionAsync(Cancellation);
        var key = (FormId(form), Receipt: FormId(location.OriginalString));
        await HoldObservationAsync(holder, locked, key);
        probe.Arm();
        await VerifyWaitingStartAsync(token => client.GetAsync(location, token), (holder, cancel, probe),
            locked == "parent" && !cancel ? ct => LockReceiptWhilePollWaitsAsync(holder, key.Receipt, ct) : null);
        await transaction.RollbackAsync(Cancellation);
        var item = await client.GetFromJsonAsync<JsonElement>(location, Cancellation);
        Assert.Equal("queued", item.GetProperty("status").GetString());
        Assert.Equal(FormId(form).ToString(), item.GetProperty("formId").GetString());
    }

    [Theory]
    [Trait("DbSpecific", "SqlServer")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckOnly_projected_admission_preserves_the_callers_cancellation_and_baseline(bool cancel)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        var probe = new CanceledBusyQuery("SELECT Id FROM Forms WITH (UPDLOCK");
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnablePublication(b, true);
            b.ConfigureTestServices(s => s.ConfigureDbContext<AppDbContext>((_, o) => o.AddInterceptors(probe)));
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(client, form);
        using var scope = host.Services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await holder.Database.BeginTransactionAsync(Cancellation);
        await HoldObservationAsync(holder, "parent", (FormId(form), 0));
        probe.Arm();
        await VerifyWaitingStartAsync(ct => client.PostAsJsonAsync(form + "/publications", new { mode = "check" }, ct), (holder, cancel, probe));
        await transaction.RollbackAsync(Cancellation);
        Assert.False(await holder.FormPublications.AnyAsync(p => p.FormId == FormId(form), Cancellation));
        Assert.False(await holder.FormDrafts.AnyAsync(d => d.FormId == FormId(form), Cancellation));
        var location = await StartCheckAsync(client, form);
        var latest = await client.GetFromJsonAsync<JsonElement>(form + "/publications/latest-check", Cancellation);
        Assert.EndsWith("/" + latest.GetProperty("id").GetString(), location.OriginalString);
    }

    private sealed class CanceledBusyQuery(string marker = "FROM FormPublications p JOIN Forms f", bool requireTransaction = true) : DbCommandInterceptor
    {
        private int _armed;
        internal TaskCompletionSource<LookupExecution> Executing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Arm() => Volatile.Write(ref _armed, 1);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Observe(command, cancellationToken);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Observe(command, cancellationToken);
            return ValueTask.FromResult(result);
        }

        private void Observe(DbCommand command, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _armed) == 1 && (!requireTransaction || command.Transaction is not null) && command.CommandText.Contains(marker, StringComparison.Ordinal))
            {
                var connection = (SqlConnection)command.Connection!;
                Executing.TrySetResult(new(connection.ServerProcessId, Stopwatch.GetTimestamp(), cancellationToken));
            }
        }
    }

    private sealed record LookupExecution(int Session, long Started, CancellationToken Token);

    private static async Task LockReceiptWhilePollWaitsAsync(AppDbContext holder, long id, CancellationToken ct)
    {
        await holder.Database.ExecuteSqlInterpolatedAsync($"""
            EXEC sp_executesql N'SET LOCK_TIMEOUT 0;
            SELECT Id FROM FormPublications WITH (XLOCK, ROWLOCK, INDEX(PK_FormPublications)) WHERE Id=@id;',
            N'@id bigint', @id={id};
            """, ct);
        TestContext.Current.TestOutputHelper!.WriteLine("SQL Server granted the receipt X lock while the polling session waited for the parent.");
    }

    private static async Task VerifyWaitingStartAsync(Func<CancellationToken, Task<HttpResponseMessage>> post,
        (AppDbContext Holder, bool Cancel, CanceledBusyQuery Probe) test, Func<CancellationToken, Task>? whileWaiting = null)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        patience.CancelAfter(TimeSpan.FromSeconds(12));
        var start = post(caller.Token);
        var execution = await test.Probe.Executing.Task.WaitAsync(patience.Token);
        var waiting = test.Holder.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM sys.dm_exec_requests WHERE session_id={execution.Session} AND blocking_session_id=@@SPID");
        while (await waiting.SingleAsync(patience.Token) == 0)
        {
            await Task.Delay(20, patience.Token);
        }
        await (whileWaiting?.Invoke(patience.Token) ?? Task.CompletedTask);
        if (test.Cancel)
        {
            using var cancellationDeadline = CancellationTokenSource.CreateLinkedTokenSource(patience.Token);
            cancellationDeadline.CancelAfter(TimeSpan.FromSeconds(1));
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(cancellationDeadline.Token));
            Assert.True(execution.Token.IsCancellationRequested);
            // SqlClient can receive the reader before it waits for the first row. EF's
            // command-canceled notification then need not fire. Verify the actual wait ends
            // well before the native three-second timeout with the holder still locked.
            while (await waiting.SingleAsync(cancellationDeadline.Token) != 0)
            {
                await Task.Delay(20, cancellationDeadline.Token);
            }
            Assert.True(Stopwatch.GetElapsedTime(execution.Started) < TimeSpan.FromSeconds(3),
                "The same server session must stop waiting before its native lock timeout.");
            return;
        }
        using var refused = await start.WaitAsync(patience.Token);
        Assert.True(Stopwatch.GetElapsedTime(execution.Started) < TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Contains("Retry", problem.GetProperty("detail").GetString());
    }
}
