using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_publication_commits_its_frozen_draft_with_one_event_and_keeps_started_responses(bool jobs)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        await using var host = PublicationHost(jobs);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        var original = await editor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        using var partial = await editor.PostAsJsonAsync($"{form}/submissions",
            new { isComplete = false, jsonData = """{"answer":"keep"}""" }, Cancellation);
        partial.EnsureSuccessStatusCode();
        var revision = await RevisionAsync(host.Services, form);
        var earlier = (await DefinitionEventsAsync(host.Services, form)).Count;

        // Act
        using var accepted = await StartAsync(client, form);
        var queued = await AcceptedAsync(accepted);
        // A save after admission does not change what is published: the publication froze version 2.
        await SaveVersionAsync(client, form, """{"title":"Next"}""");
        var outcome = await FinishAsync((host.Services, jobs), client, accepted.Headers.Location!);

        // Assert
        Assert.Equal("queued", queued.GetProperty("status").GetString());
        Assert.Equal(TimeSpan.FromSeconds(2), accepted.Headers.RetryAfter!.Delta);
        Assert.Equal($"{form}/publications/{queued.GetProperty("id").GetString()}", accepted.Headers.Location!.OriginalString);
        Assert.Equal("completed", outcome.GetProperty("status").GetString());
        Assert.Equal("published", outcome.GetProperty("outcome").GetString());
        Assert.Equal("2", outcome.GetProperty("definitionNumber").GetString());
        Assert.Equal("2", outcome.GetProperty("draftVersion").GetString());
        var live = await editor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        Assert.Equal(outcome.GetProperty("definitionId").GetString(), live.GetProperty("id").GetString());
        Assert.Equal(EDITED, live.GetProperty("jsonData").GetString());
        Assert.Equal(revision + 1, await RevisionAsync(host.Services, form));
        var raised = Assert.Single((await DefinitionEventsAsync(host.Services, form)).Skip(earlier));
        Assert.Equal((revision + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), raised.GetProperty("revision").ToString());
        await AssertPartialKeptAsync(editor, form, original.GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_pending_publication_owns_the_slot_and_stale_or_invalid_requests_cannot_take_it()
    {
        // Arrange: jobs stay stopped, so the first publication stays queued.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, editor);

        // Act
        using var missing = await StartAsync(client, form);
        await SaveVersionAsync(client, form, EDITED);
        using var invalid = await StartAsync(client, form, new { partials = new { policy = "move_all" } });
        client.DefaultRequestHeaders.IfMatch.Clear();
        client.DefaultRequestHeaders.IfMatch.ParseAdd("\"1\"");
        using var stale = await StartAsync(client, form);
        client.DefaultRequestHeaders.IfMatch.Clear();
        client.DefaultRequestHeaders.IfMatch.Add(stale.Headers.ETag!);
        var replies = await Task.WhenAll(StartAsync(client, form), StartAsync(client, form));

        // Assert
        Assert.Equal(HttpStatusCode.PreconditionRequired, missing.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal("\"2\"", stale.Headers.ETag!.Tag);
        var winner = await stale.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal(EDITED, winner.GetProperty("draft").GetProperty("jsonData").GetString());
        using var accepted = Assert.Single(replies, r => r.StatusCode == HttpStatusCode.Accepted);
        using var busy = Assert.Single(replies, r => r.StatusCode == HttpStatusCode.Conflict);
        var existing = await busy.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal("publication_in_progress", existing.GetProperty("errorCode").GetString());
        Assert.EndsWith("/" + existing.GetProperty("publicationId").GetString(), accepted.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task A_blocking_finding_stays_refused_even_if_a_proof_is_sent()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, BLOCKED);
        var report = await CheckAsync(client, form);
        var key = report.GetProperty("findings").EnumerateArray().First(f => f.GetProperty("blocking").GetBoolean()).GetProperty("key").GetString()!;

        // Act
        using var start = await SubmitConsentAsync(client, form, [(key, "unissued")]);
        var refused = await PollAsync(client, start.Headers.Location!);

        // Assert
        Assert.Equal("refused", refused.GetProperty("status").GetString());
        Assert.Equal("block", refused.GetProperty("findings").GetProperty("outcome").GetString());
        var blocker = refused.GetProperty("findings").GetProperty("findings").EnumerateArray().First(f => f.GetProperty("blocking").GetBoolean());
        Assert.False(blocker.TryGetProperty("reviewToken", out _));
        await AssertLiveAsync(editor, form, PUBLISHED);
    }

    [Fact]
    public async Task A_refused_warning_publishes_with_its_review_proofs_and_the_same_content_is_unchanged()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, WARNED);

        // Act
        using var first = await StartAsync(client, form);
        var refused = await PollAsync(client, first.Headers.Location!);
        var proofs = ReviewProofs(refused);
        using var retry = await SubmitConsentAsync(client, form, proofs);
        var published = await PollAsync(client, retry.Headers.Location!);
        using var again = await SubmitConsentAsync(client, form, proofs);
        var unchanged = await PollAsync(client, again.Headers.Location!);

        // Assert
        Assert.Equal("refused", refused.GetProperty("status").GetString());
        Assert.NotEmpty(proofs);
        Assert.Equal("published", published.GetProperty("outcome").GetString());
        Assert.Equal("1", published.GetProperty("definitionNumber").GetString());
        Assert.Equal("unchanged", unchanged.GetProperty("outcome").GetString());
        Assert.Equal(published.GetProperty("definitionId").GetString(), unchanged.GetProperty("definitionId").GetString());
        Assert.Equal("1", unchanged.GetProperty("definitionNumber").GetString());
        Assert.Single(await DefinitionEventsAsync(host.Services, form));
    }

    [Fact]
    public async Task Publishing_an_untouched_legacy_form_inserts_a_published_version_that_legacy_routes_cannot_rewrite()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await ObserveBaselineAsync(client, form);
        var legacy = await editor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        var revision = await RevisionAsync(host.Services, form);
        var earlier = (await DefinitionEventsAsync(host.Services, form)).Count;

        // Act
        using var accepted = await StartAsync(client, form);
        var outcome = await PollAsync(client, accepted.Headers.Location!);
        var published = outcome.GetProperty("definitionId").GetString();
        using var put = await editor.PutAsJsonAsync($"{form}/definitions/{published}", new { isDraft = false, jsonData = EDITED }, Cancellation);
        // The live row moved, so the version-zero baseline is read again.
        await ObserveBaselineAsync(client, form);
        using var again = await StartAsync(client, form);
        await AcceptedAsync(again);
        var repeated = await PollAsync(client, again.Headers.Location!);

        // Assert
        Assert.Equal("published", outcome.GetProperty("outcome").GetString());
        Assert.NotEqual(legacy.GetProperty("id").GetString(), published);
        Assert.Equal("2", outcome.GetProperty("definitionNumber").GetString());
        Assert.Equal(revision + 1, await RevisionAsync(host.Services, form));
        Assert.Single((await DefinitionEventsAsync(host.Services, form)).Skip(earlier));
        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
        await AssertLiveAsync(editor, form, PUBLISHED);
        Assert.Equal("unchanged", repeated.GetProperty("outcome").GetString());
        Assert.Equal(published, repeated.GetProperty("definitionId").GetString());
    }

    [Fact]
    public async Task A_cancelled_check_job_releases_the_form_and_keeps_the_live_version()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var accepted = await StartAsync(client, form);
        var started = await AcceptedAsync(accepted);

        // Act
        await CancelCheckJobAsync(host.Services, started.GetProperty("id").GetString()!);
        var stopped = await PollAsync(client, accepted.Headers.Location!);

        // Assert
        Assert.Equal("failed", stopped.GetProperty("status").GetString());
        Assert.NotNull(stopped.GetProperty("failureReason").GetString());
        await AssertLiveAsync(editor, form, PUBLISHED);
        using var again = await StartAsync(client, form);
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
    }

    [Fact]
    public async Task An_edit_grant_without_publish_is_denied_publishing_but_reads_the_latest_check()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        using var creator = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        var form = await CreateFormAsync(creator);
        await ObserveBaselineAsync(creator, form);
        await RevokeCreatorGrantAsync(world, "forms.publish");

        // Act
        using var start = await StartAsync(creator, form);
        using var check = await StartCheckAsync(creator, form);
        using var poll = await creator.GetAsync($"{form}/publications/1", Cancellation);
        using var running = await creator.GetAsync($"{form}/publications/running", Cancellation);
        using var latest = await creator.GetAsync($"{form}/publications/latest-check", Cancellation);
        using var save = await creator.PutAsJsonAsync($"{form}/draft", new { jsonData = EDITED }, Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, start.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, check.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, poll.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, running.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, latest.StatusCode);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
    }

    [Fact]
    public async Task A_legacy_definition_write_refuses_to_change_a_published_version()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var accepted = await StartAsync(client, form);
        var published = await PollAsync(client, accepted.Headers.Location!);
        var definition = published.GetProperty("definitionId").GetString();

        // Act
        using var patchActive = await editor.PatchAsJsonAsync($"{form}/definition", new { jsonData = PUBLISHED }, Cancellation);
        using var putById = await editor.PutAsJsonAsync($"{form}/definitions/{definition}", new { isDraft = false, jsonData = PUBLISHED }, Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.Conflict, patchActive.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, putById.StatusCode);
        var problem = await patchActive.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal(FormDefinition.PUBLISHED_VERSION_IS_READ_ONLY, problem.GetProperty("detail").GetString());
        await AssertLiveAsync(editor, form, EDITED);
    }

    private static async Task CancelCheckJobAsync(IServiceProvider services, string id)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IJobsDbContext>();
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        patience.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            var job = await db.BackgroundJobs.SingleOrDefaultAsync(j => j.DedupKey == id + ":check", patience.Token);
            if (job is not null)
            {
                job.Cancel(DateTime.UtcNow, TimeSpan.FromDays(1));
                await db.SaveChangesAsync(patience.Token);
                return;
            }
            await Task.Delay(100, patience.Token);
        }
    }
}
