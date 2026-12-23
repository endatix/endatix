using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Endatix.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>A discard and a publication of the same form never both succeed.</summary>
public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_discard_is_refused_until_the_publication_ends_while_saving_goes_on(bool guarded)
    {
        // Arrange: the jobs have not started, so the publication stays queued.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var accepted = await StartAsync(client, form);
        var publication = await AcceptedAsync(accepted);

        // Act
        using var refused = await DiscardAsync(client, form, guarded);

        // Assert
        await AssertPublishingAsync(refused, publication);
        using var kept = await client.GetAsync($"{form}/draft", Cancellation);
        Assert.Equal(client.DefaultRequestHeaders.IfMatch.Single(), kept.Headers.ETag);
        await SaveVersionAsync(client, form, """{"title":"Saved meanwhile"}""");
        var ended = await FinishAsync((host.Services, true), client, accepted.Headers.Location!);
        Assert.Equal("published", ended.GetProperty("outcome").GetString());
        using var discarded = await DiscardAsync(client, form, guarded);
        await AssertDraftIsAsync(discarded, EDITED);
    }

    [Fact]
    public async Task A_discard_works_again_after_a_refused_publication()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, BLOCKED);
        using var accepted = await StartAsync(client, form);
        var ended = await PollAsync(client, accepted.Headers.Location!);

        // Act
        using var discarded = await DiscardAsync(client, form, guarded: false);

        // Assert
        Assert.Equal("refused", ended.GetProperty("status").GetString());
        discarded.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_discard_works_again_after_a_publication_at_version_zero_failed()
    {
        // Arrange: a legacy edit after the admission makes the publication fail.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, editor);
        await ObserveBaselineAsync(client, form);
        using var accepted = await StartAsync(client, form);
        using var refused = await DiscardAsync(client, form, guarded: false);
        await AssertPublishingAsync(refused, await AcceptedAsync(accepted));
        await PatchLiveAsync(editor, form, EDITED);
        var ended = await FinishAsync((host.Services, true), client, accepted.Headers.Location!);
        await ObserveBaselineAsync(client, form);

        // Act
        using var discarded = await DiscardAsync(client, form, guarded: false);

        // Assert
        Assert.Equal("failed", ended.GetProperty("status").GetString());
        await AssertDraftIsAsync(discarded, EDITED);
    }

    [Theory]
    [InlineData("check")]
    [InlineData("live already")]
    public async Task A_run_that_can_no_longer_change_the_live_form_does_not_block_a_discard(string run)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var accepted = run == "check" ? await StartCheckAsync(client, form) : await StartAsync(client, form);
        await AcceptedAsync(accepted);
        if (run == "live already")
        {
            // The version is live and only the follow-up work is left.
            using var scope = host.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().FormPublications.Where(p => p.FormId == FormId(form))
                .ExecuteUpdateAsync(row => row.SetProperty(p => p.Status, "published").SetProperty(p => p.CommittedAt, DateTime.UtcNow), Cancellation);
        }

        // Act
        using var discarded = await DiscardAsync(client, form, guarded: false);

        // Assert
        discarded.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_discard_waits_for_a_start_that_came_first_and_is_refused(bool guarded)
    {
        // Arrange: the start has written its publication and not committed it yet.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var request = await DiscardOfAsync(client, form, guarded);
        await using var started = new StartedRequests();
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAtCommitAfter(PublicationInsert());
        var start = started.Add(StartAsync(client, form));
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        // Act
        var discard = started.Add(client.SendAsync(request, Cancellation));
        await Task.Delay(TimeSpan.FromSeconds(1), Cancellation);
        var waited = !discard.IsCompleted;
        pause.Release();
        using var accepted = await start;
        using var refused = await discard;

        // Assert
        Assert.True(waited, "The discard finished while a publication was being admitted.");
        await AssertPublishingAsync(refused, await AcceptedAsync(accepted));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_start_waits_for_a_discard_that_came_first_and_is_stale(bool guarded)
    {
        // Arrange: the discard has written the draft and not committed it yet.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var request = await DiscardOfAsync(client, form, guarded);
        await using var started = new StartedRequests();
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAtCommitAfter(DraftOperationsWrite());
        var discard = started.Add(client.SendAsync(request, Cancellation));
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        // Act
        var start = started.Add(StartAsync(client, form));
        await Task.Delay(TimeSpan.FromSeconds(1), Cancellation);
        var waited = !start.IsCompleted;
        pause.Release();
        using var discarded = await discard;
        using var stale = await start;

        // Assert
        Assert.True(waited, "The start finished while the draft was being discarded.");
        discarded.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_discard_waiting_past_the_publication_lock_timeout_is_busy_and_keeps_the_draft(bool guarded)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenant = await db.Forms.Where(f => f.Id == FormId(form)).Select(f => f.TenantId).SingleAsync(Cancellation);
        await using var held = await scope.ServiceProvider.GetRequiredService<ITransactionLock>().BeginLockedTransactionAsync(db.Database,
            new TransactionLockRequest(TransactionLockScopes.FormPublication,
                string.Create(CultureInfo.InvariantCulture, $"{tenant}:{FormId(form)}")), Cancellation);

        // Act
        using var busy = await DiscardAsync(client, form, guarded);

        // Assert
        await AssertBusyAsync(busy);
        await held.RollbackAsync(Cancellation);
        using var kept = await client.GetAsync($"{form}/draft", Cancellation);
        Assert.Equal(client.DefaultRequestHeaders.IfMatch.Single(), kept.Headers.ETag);
    }

    [Fact]
    [Trait("DbSpecific", "SqlServer")]
    public async Task A_discard_that_waits_for_a_stage_to_save_its_publication_is_busy()
    {
        // Arrange: a stage saves the publication's row without the form's lock, so the discard waits on the row.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var accepted = await StartAsync(client, form);
        await AcceptedAsync(accepted);
        using var scope = host.Services.CreateScope();
        var stage = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var saving = await stage.Database.BeginTransactionAsync(Cancellation);
        await stage.FormPublications.Where(p => p.FormId == FormId(form)).ExecuteUpdateAsync(row => row.SetProperty(p => p.Status, "checking"), Cancellation);

        // Act
        using var busy = await DiscardAsync(client, form, guarded: false);

        // Assert
        await AssertBusyAsync(busy);
    }

    [Fact]
    public async Task A_discard_the_database_rolls_back_at_its_row_locks_says_so_and_keeps_the_draft()
    {
        // Arrange: the driver's own deadlock error, as a lock statement reports it, not a save.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var fault = host.Services.GetRequiredService<AppCommandGate>().FailAt(LiveRowsLock(),
            new PostgresException("deadlock detected", "ERROR", "ERROR", PostgresErrorCodes.DeadlockDetected));

        // Act
        using var rolledBack = await DiscardAsync(client, form, guarded: false);

        // Assert
        Assert.True(fault.Reached.IsCompletedSuccessfully, "the lock statement was refused");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, rolledBack.StatusCode);
        Assert.Equal("draft_write_rolled_back", (await rolledBack.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("errorCode").GetString());
        using var kept = await client.GetAsync($"{form}/draft", Cancellation);
        Assert.Equal(client.DefaultRequestHeaders.IfMatch.Single(), kept.Headers.ETag);
    }

    private static async Task AssertBusyAsync(HttpResponseMessage busy)
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
        Assert.NotNull(busy.Headers.RetryAfter);
        Assert.Equal("draft_busy", (await busy.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("errorCode").GetString());
    }

    private static async Task<HttpResponseMessage> DiscardAsync(HttpClient client, string form, bool guarded)
    {
        using var request = await DiscardOfAsync(client, form, guarded);
        return await client.SendAsync(request, Cancellation);
    }

    /// <summary>A discard of the client's draft version, which its default If-Match names.</summary>
    private static async Task<HttpRequestMessage> DiscardOfAsync(HttpClient client, string form, bool guarded)
    {
        HttpRequestMessage request = new(HttpMethod.Delete, $"{form}/draft");
        if (guarded)
        {
            request.Headers.Add("If-Live-Target", await LiveTargetAsync(client, form));
        }

        return request;
    }

    private static async Task AssertPublishingAsync(HttpResponseMessage refused, JsonElement publication)
    {
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal("publication_in_progress", problem.GetProperty("errorCode").GetString());
        Assert.Equal(publication.GetProperty("id").GetString(), problem.GetProperty("publicationId").GetString());
    }

    private static async Task AssertDraftIsAsync(HttpResponseMessage discarded, string expected)
    {
        discarded.EnsureSuccessStatusCode();
        var draft = await discarded.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(expected),
            JsonSerializer.Deserialize<JsonElement>(draft.GetProperty("jsonData").GetString()!)));
    }

    [GeneratedRegex("""INSERT INTO ["\[]FormPublications["\]]""")]
    private static partial Regex PublicationInsert();

    [GeneratedRegex(@"FOR NO KEY UPDATE OF d|WITH \(UPDLOCK, FORCESEEK, INDEX\(PK_FormDefinitions\)\)")]
    private static partial Regex LiveRowsLock();
}
