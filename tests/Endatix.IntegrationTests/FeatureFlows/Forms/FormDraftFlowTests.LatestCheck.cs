using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Latest_check_never_combines_an_old_draft_with_a_later_check_completion(bool projected)
    {
        // Arrange a queued preview. The writer either edits a saved head or replaces its
        // projected live definition with a different ID carrying the very same JSON.
        using var writer = await EditorAsync();
        var form = await CreateFormAsync(writer);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => EnablePublication(b, true));
        using var reader = host.CreateClient();
        reader.DefaultRequestHeaders.Authorization = writer.DefaultRequestHeaders.Authorization;
        var baseline = await ObserveCheckHeadAsync((reader, writer), form, projected);
        var location = await StartCheckAsync(reader, form);
        var gate = host.Services.GetRequiredService<AppCommandGate>();
        using var pause = gate.PauseAt(LatestCheckSelection());

        // Act
        var reading = reader.GetFromJsonAsync<JsonElement>(form + "/publications/latest-check", Cancellation);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(10), Cancellation);
        var change = projected
            ? ReplaceProjectedSelectionAsync(host.Services, FormId(form))
            : EditCheckedHeadAsync(writer, form);
        if (pause.Connection is SqlConnection sql &&
            await WriterWaitsForReaderAsync(host.Services, sql.ServerProcessId, change))
        {
            pause.Release();
        }
        await change.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        await CompleteQueuedCheckAsync(host.Services, reader, location);
        pause.Release();

        // Assert
        var observed = await reading;
        Assert.EndsWith("/" + observed.GetProperty("id").GetString(), location.OriginalString);
        Assert.Equal("queued", observed.GetProperty("status").GetString());
        await AssertStaleThenMissingAsync(reader, form, (baseline, gate));
    }

    private static async Task EditCheckedHeadAsync(HttpClient writer, string form)
    {
        using var changed = await writer.PutAsJsonAsync(form + "/draft", new { jsonData = """{"title":"Next draft"}""" }, Cancellation);
        changed.EnsureSuccessStatusCode();
    }

    private static async Task ReplaceProjectedSelectionAsync(IServiceProvider services, long formId)
    {
        // An expansion writer could select a new row with identical content and
        // leave the draft at zero. A cutover HTTP publish deliberately coalesces it.
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var form = await db.Forms.Include(f => f.ActiveDefinition).SingleAsync(f => f.Id == formId, Cancellation);
        var previous = form.ActiveDefinition!;
        InstallVersion(db, form, PUBLISHED);
        await db.SaveChangesAsync(Cancellation);
        Assert.NotEqual(previous.Id, form.ActiveDefinitionId);
        Assert.Equal(previous.ContentHash, form.ActiveDefinition!.ContentHash);
    }

    private static async Task<string?> ObserveCheckHeadAsync((HttpClient Reader, HttpClient Writer) clients, string form, bool projected)
    {
        if (projected)
        {
            return await ObserveBaselineAsync(clients.Reader, form);
        }
        await SaveVersionAsync(clients.Reader, form, EDITED);
        clients.Writer.DefaultRequestHeaders.IfMatch.Add(clients.Reader.DefaultRequestHeaders.IfMatch.Single());
        return null;
    }

    private async Task AssertStaleThenMissingAsync(HttpClient reader, string form, (string? Baseline, AppCommandGate Gate) observed)
    {
        var url = form + "/publications/latest-check";
        using var stale = await ReadWithoutSecondAdmissionAsync(reader, url, observed.Gate);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(observed.Baseline is null ? "\"3\"" : "\"0\"", stale.Headers.ETag!.Tag);
        var winner = (await stale.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("draft");
        var expected = JsonSerializer.Deserialize<JsonElement>(observed.Baseline is null ? """{"title":"Next draft"}""" : PUBLISHED);
        Assert.True(JsonElement.DeepEquals(expected, JsonSerializer.Deserialize<JsonElement>(winner.GetProperty("jsonData").GetString()!)));
        reader.DefaultRequestHeaders.IfMatch.Clear();
        reader.DefaultRequestHeaders.IfMatch.Add(stale.Headers.ETag);
        if (observed.Baseline is not null)
        {
            var token = winner.GetProperty("baselineToken").GetString();
            Assert.NotEqual(observed.Baseline, token);
            reader.DefaultRequestHeaders.Remove("If-Draft-Baseline");
            reader.DefaultRequestHeaders.Add("If-Draft-Baseline", token);
        }
        using var missing = await reader.GetAsync(url, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        await AssertOnlyWriterChangesAsync(form, observed.Baseline is not null);
    }

    private static async Task<HttpResponseMessage> ReadWithoutSecondAdmissionAsync(HttpClient reader, string url, AppCommandGate gate)
    {
        using var fault = gate.FailAt(PendingUpgradeRead(), new InvalidOperationException("The stale response read the draft twice."), skip: 1);
        return await reader.GetAsync(url, Cancellation);
    }

    private static async Task CompleteQueuedCheckAsync(IServiceProvider services, HttpClient reader, Uri location)
    {
        var jobs = BackgroundWork.Of(services);
        await jobs.StartJobsAsync(Cancellation);
        try
        {
            Assert.Equal("checked", (await PollAsync(reader, location)).GetProperty("status").GetString());
        }
        finally
        {
            await jobs.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<bool> WriterWaitsForReaderAsync(IServiceProvider services, int session, Task change)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var waiting = db.Database.SqlQuery<int>($"""
            SELECT count(*) AS [Value] FROM sys.dm_exec_requests WHERE database_id=DB_ID() AND blocking_session_id={session}
            """);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        patience.CancelAfter(TimeSpan.FromSeconds(10));
        while (!change.IsCompleted)
        {
            if (await waiting.SingleAsync(patience.Token) > 0)
            {
                return true;
            }
            await Task.Delay(20, patience.Token);
        }
        return false;
    }

    private async Task AssertOnlyWriterChangesAsync(string form, bool projected)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = FormId(form);
        Assert.Single(await db.FormPublications.Where(p => p.FormId == id).ToListAsync(Cancellation));
        Assert.Equal(projected ? 0 : 3, await db.FormDraftOperations.CountAsync(o => o.FormId == id, Cancellation));
        Assert.Equal(!projected, await db.FormDrafts.AnyAsync(d => d.FormId == id, Cancellation));
    }

    [GeneratedRegex("""CheckAttempt[\]"] DESC""")]
    private static partial Regex LatestCheckSelection();
}
