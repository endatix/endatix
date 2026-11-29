using System.Net.Http.Json;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    [Trait("DbSpecific", "SqlServer")]
    public async Task A_legacy_publisher_and_an_in_flight_diff_complete_without_losing_either_request()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await EditDraftAsync(editor, form);
        var probe = new CanceledBusyQuery();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableLegacyPublishing(b);
            b.ConfigureTestServices(s => s.ConfigureDbContext<AppDbContext>((_, options) => options.AddInterceptors(probe)));
        });
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        using var pause = fixture.Factory.Services.GetRequiredService<AppCommandGate>().PauseAt(PendingUpgradeRead());
        var reading = editor.GetAsync(form + DIFF, Cancellation);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        var readerSession = Assert.IsType<SqlConnection>(pause.Connection).ServerProcessId;
        probe.Arm();
        var writing = publisher.PutAsJsonAsync(form + "/definition", new { isDraft = false, jsonData = """{"title":"New live"}""" }, Cancellation);
        try
        {
            var execution = await probe.Executing.Task.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
            await ObserveLegacyWriterWaitAsync(host.Services, execution.Session, readerSession);
        }
        finally
        {
            pause.Release();
        }
        using var original = await reading;
        using var saved = await writing;
        await AssertComparisonAsync(original, ("\"2\"", 1), ("Live", "Edited"));
        saved.EnsureSuccessStatusCode();
    }

    private static async Task ObserveLegacyWriterWaitAsync(IServiceProvider services, int writer, int reader)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var wait = db.Database.SqlQuery<string>($"""
            SELECT CASE WHEN sql.text LIKE '%FROM FormPublications p JOIN Forms f%'
                THEN 'unfinished publication lookup' ELSE 'subsequent writer command' END AS [Value]
            FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) sql
            WHERE r.session_id={writer} AND r.blocking_session_id={reader}
            """);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        string? phase;
        while ((phase = await wait.SingleOrDefaultAsync(timeout.Token)) is null)
        {
            await Task.Delay(20, timeout.Token);
        }
        TestContext.Current.TestOutputHelper!.WriteLine($"Legacy publisher session {writer} blocked by paused comparison {reader} at {phase}.");
    }
}
