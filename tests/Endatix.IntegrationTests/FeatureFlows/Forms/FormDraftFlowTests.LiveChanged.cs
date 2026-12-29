using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Features.FormPublications;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    private const string OUTSIDE = """{"title":"Changed by a script","pages":[]}""";
    private const string OUTSIDE_AGAIN = """{"title":"Changed again","pages":[]}""";
    private const string LIVE_CHANGED = "draft/live-changed";

    [Fact]
    public async Task Publishing_a_draft_over_a_newer_live_change_needs_a_yes_to_that_change()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        await SaveLiveAsync(client, form, OUTSIDE);

        // Act
        using var unaware = await StartAsync(client, form);
        var refused = await PollAsync(client, unaware.Headers.Location!);
        await SaveLiveAsync(client, form, OUTSIDE_AGAIN);
        using var outdated = await SubmitConsentAsync(client, form, ReviewProofs(refused));
        var refusedAgain = await PollAsync(client, outdated.Headers.Location!);
        using var accepted = await SubmitConsentAsync(client, form, ReviewProofs(refusedAgain));
        var published = await PollAsync(client, accepted.Headers.Location!);

        // Assert
        Assert.Equal("refused", refused.GetProperty("status").GetString());
        Assert.Equal(LIVE_CHANGED + ":", Assert.Single(ReviewProofs(refused)).Key);
        Assert.Equal("refused", refusedAgain.GetProperty("status").GetString());
        Assert.Equal("completed", published.GetProperty("status").GetString());
        await AssertLiveAsync(client, form, EDITED);
        Assert.False(await WarnsOfLiveChangeAsync(client, form));
    }

    [Theory]
    [InlineData("draft edited only", false)]
    [InlineData("live changed", true)]
    [InlineData("live changed to the draft's survey", false)]
    [InlineData("live changed, draft discarded and edited", false)]
    [InlineData("live changed before the draft started", false)]
    public async Task The_draft_check_warns_only_of_a_live_change_the_draft_has_not_seen(string history, bool warns)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        if (history.EndsWith("before the draft started", StringComparison.Ordinal))
        {
            await SaveLiveAsync(editor, form, OUTSIDE);
        }
        await SaveVersionAsync(editor, form, EDITED);
        if (history == "live changed to the draft's survey")
        {
            await SaveLiveAsync(editor, form, EDITED);
        }
        if (history is "live changed" or "live changed, draft discarded and edited")
        {
            await SaveLiveAsync(editor, form, OUTSIDE);
        }
        if (history.EndsWith("discarded and edited", StringComparison.Ordinal))
        {
            await DiscardAsync(editor, form);
            await SaveVersionAsync(editor, form, EDITED);
        }

        // Act
        var warned = await WarnsOfLiveChangeAsync(editor, form);

        // Assert
        Assert.Equal(warns, warned);
    }

    [Fact]
    public async Task A_form_that_was_never_published_has_no_live_change_to_warn_of()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await SaveVersionAsync(editor, form, EDITED);

        // Act
        await PatchLiveAsync(editor, form, OUTSIDE);

        // Assert
        Assert.False(await WarnsOfLiveChangeAsync(editor, form));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_live_change_after_the_checks_refuses_the_publication_with_that_change(bool jobs)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        await using var host = WithStage(PublicationHost(jobs), ChangesLiveOnce(editor, form, OUTSIDE_AGAIN));
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);

        // Act
        using var started = await StartAsync(client, form);
        var refused = await FinishAsync((host.Services, jobs), client, started.Headers.Location!);

        // Assert
        await AssertRefusedUntilAcceptedAsync((host.Services, jobs), (client, form), refused);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_live_change_during_the_commit_refuses_the_publication_with_that_change(bool acceptsEarlierChange, bool byId)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        var proofs = acceptsEarlierChange ? await ChangeLiveAndReviewAsync(client, editor, form) : Array.Empty<(string, string)>();
        var live = (await editor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation)).GetProperty("id").GetString();
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAt(LiveRowLock());

        // Act
        using var started = await SubmitConsentAsync(client, form, proofs);
        var finishing = FinishAsync((host.Services, false), client, started.Headers.Location!);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        // The by-id route changes the version's row only, not the form's.
        if (byId)
        {
            using var written = await editor.PutAsJsonAsync($"{form}/definitions/{live}",
                new { isDraft = false, jsonData = OUTSIDE_AGAIN }, Cancellation);
            written.EnsureSuccessStatusCode();
        }
        else
        {
            await AddLiveVersionAsync(editor, form, OUTSIDE_AGAIN);
        }
        pause.Release();
        var refused = await finishing;

        // Assert
        await AssertRefusedUntilAcceptedAsync((host.Services, false), (client, form), refused);
    }

    [Fact]
    public async Task A_legacy_writer_that_inserts_while_the_commit_holds_the_form_never_deadlocks_the_recheck()
    {
        // Arrange: the legacy request is about to insert its version, and the commit holds the rows it compares.
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        var gate = host.Services.GetRequiredService<AppCommandGate>();
        using var writing = gate.PauseAt(LegacySave());
        var write = client.PostAsJsonAsync($"{form}/definitions", new { isDraft = false, jsonData = OUTSIDE }, Cancellation);
        await writing.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        using var committing = gate.PauseAt(LiveRowLock());
        using var started = await StartAsync(client, form);
        await committing.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        using var holding = gate.PauseAt(FormWithLiveRead());
        committing.Release();
        await holding.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        // Act: the insert waits for the form, then the commit runs everything it does under its locks.
        writing.Release();
        await Task.Delay(TimeSpan.FromSeconds(1), Cancellation);
        var waited = !write.IsCompleted;
        holding.Release();
        var outcome = await PollAsync(client, started.Headers.Location!);
        using var written = await write;

        // Assert: a deadlock would have failed one of the two. The legacy save read the form before the commit changed it.
        Assert.True(waited, "The legacy insert finished while the commit held the form's rows.");
        Assert.Equal("completed", outcome.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, written.StatusCode);
        await AssertLiveAsync(client, form, EDITED);
    }

    [Fact]
    public async Task A_published_draft_is_warned_when_an_older_route_restores_the_survey_it_started_from()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var started = await StartAsync(client, form);
        await PollAsync(client, started.Headers.Location!);
        await SaveVersionAsync(client, form, """{"title":"Edited more","pages":[]}""");
        var beforeRestore = await WarnsOfLiveChangeAsync(client, form);

        // Act
        await AddLiveVersionAsync(client, form, PUBLISHED);

        // Assert
        Assert.False(beforeRestore);
        Assert.True(await WarnsOfLiveChangeAsync(client, form));
    }

    [Theory]
    [InlineData(new[] { EDITED }, EDITED, false)]
    [InlineData(new[] { EDITED, OUTSIDE }, EDITED, true)]
    public async Task A_published_draft_is_warned_only_when_an_older_route_changes_its_last_publication(
        string[] publications, string restored, bool warns)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        foreach (var publication in publications)
        {
            await SaveVersionAsync(client, form, publication);
            await PublishAsync(client, form);
        }
        await SaveVersionAsync(client, form, """{"title":"Edited more","pages":[]}""");

        // Act
        await AddLiveVersionAsync(client, form, restored);

        // Assert
        Assert.Equal(warns, await WarnsOfLiveChangeAsync(client, form));
    }

    [Fact]
    public async Task A_discard_after_a_publish_makes_the_older_routes_change_the_new_start()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        await PublishAsync(client, form);
        await AddLiveVersionAsync(client, form, OUTSIDE);
        var beforeDiscard = await WarnsOfLiveChangeAsync(client, form);

        // Act
        await DiscardAsync(client, form);
        await SaveVersionAsync(client, form, EDITED);

        // Assert
        Assert.True(beforeDiscard);
        Assert.False(await WarnsOfLiveChangeAsync(client, form));
    }

    [Fact]
    public async Task A_frozen_draft_is_compared_with_its_own_start_not_with_a_later_discard()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor);
        var saved = await SaveVersionAsync(editor, form, EDITED);
        await SaveLiveAsync(editor, form, OUTSIDE);
        await DiscardAsync(editor, form);
        using var scope = world.Services.CreateScope();
        var frozen = new CheckFormJson(world.Tenants[0].Id, FormId(form), 2, saved.GetProperty("contentHash").GetString()!, EDITED,
            FormCheckStage.Publication);

        // Act
        var report = await scope.ServiceProvider.GetRequiredService<ISender>().Send(frozen, Cancellation);

        // Assert
        Assert.Contains(report.Value.Findings, finding => finding.Code == LIVE_CHANGED);
    }

    /// <summary>A check stage that adds a live version the first time it runs, after the checks of the draft.</summary>
    private static ExtraStage ChangesLiveOnce(HttpClient editor, string form, string json)
    {
        var lands = true;
        return new(PublicationPhase.BeforeCommit, async _ =>
        {
            if (lands)
            {
                lands = false;
                await AddLiveVersionAsync(editor, form, json);
            }
            return Result<FormCheckReport?>.Success(null);
        });
    }

    /// <summary>Changes the live form and reads the proofs that accept that change.</summary>
    private static async Task<(string Key, string Token)[]> ChangeLiveAndReviewAsync(HttpClient client, HttpClient editor, string form)
    {
        await AddLiveVersionAsync(editor, form, OUTSIDE);
        using var unaware = await StartAsync(client, form);
        return ReviewProofs(await PollAsync(client, unaware.Headers.Location!));
    }

    /// <summary>The publication was refused for the live change, and accepting that change publishes the draft.</summary>
    private static async Task AssertRefusedUntilAcceptedAsync((IServiceProvider Services, bool Jobs) host,
        (HttpClient Client, string Form) at, JsonElement refused)
    {
        var (client, form) = at;
        Assert.Equal("refused", refused.GetProperty("status").GetString());
        var warning = Assert.Single(refused.GetProperty("findings").GetProperty("findings").EnumerateArray());
        Assert.Equal(LIVE_CHANGED, warning.GetProperty("code").GetString());
        await AssertLiveAsync(client, form, OUTSIDE_AGAIN);

        using var accepted = await SubmitConsentAsync(client, form, ReviewProofs(refused));
        var published = await FinishAsync(host, client, accepted.Headers.Location!);

        Assert.Equal("completed", published.GetProperty("status").GetString());
        await AssertLiveAsync(client, form, EDITED);
    }

    /// <summary>Publishes a draft whose live form an older route changed, accepting that change.</summary>
    private static async Task PublishOverLiveChangeAsync(HttpClient client, string form)
    {
        using var unaware = await StartAsync(client, form);
        var proofs = ReviewProofs(await PollAsync(client, unaware.Headers.Location!));
        Assert.Equal(LIVE_CHANGED + ":", Assert.Single(proofs).Key);
        using var accepted = await SubmitConsentAsync(client, form, proofs);
        Assert.Equal("published", (await PollAsync(client, accepted.Headers.Location!)).GetProperty("outcome").GetString());
    }

    private static async Task SaveLiveAsync(HttpClient client, string form, string json)
    {
        using var saved = await client.PatchAsJsonAsync($"{form}/definition", new { isDraft = false, jsonData = json }, Cancellation);
        saved.EnsureSuccessStatusCode();
    }

    private static async Task AddLiveVersionAsync(HttpClient client, string form, string json)
    {
        using var added = await client.PostAsJsonAsync($"{form}/definitions", new { isDraft = false, jsonData = json }, Cancellation);
        added.EnsureSuccessStatusCode();
    }

    private static async Task DiscardAsync(HttpClient client, string form)
    {
        using var discarded = await client.DeleteAsync($"{form}/draft", Cancellation);
        discarded.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.IfMatch.Clear();
        client.DefaultRequestHeaders.IfMatch.Add(discarded.Headers.ETag!);
    }

    private static async Task<bool> WarnsOfLiveChangeAsync(HttpClient client, string form)
    {
        var report = await CheckAsync(client, form);
        var warning = report.GetProperty("findings").EnumerateArray()
            .SingleOrDefault(f => f.GetProperty("code").GetString() == LIVE_CHANGED);
        if (warning.ValueKind == JsonValueKind.Undefined)
        {
            return false;
        }
        Assert.Equal("warn", report.GetProperty("outcome").GetString());
        Assert.True(warning.GetProperty("requiresAck").GetBoolean());
        Assert.False(warning.GetProperty("blocking").GetBoolean());
        return true;
    }
}
