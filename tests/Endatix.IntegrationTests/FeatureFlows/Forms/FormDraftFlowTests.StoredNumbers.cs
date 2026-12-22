using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Repositories;
using Endatix.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>A publication commit stores the numbers its form's older versions already show.</summary>
public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task Publishing_stores_the_number_each_live_version_showed_and_never_changes_a_stored_one()
    {
        // Arrange: create (shows 1), publish, bind a response, then save by the old route (shows 3).
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        var shown = new List<(string Id, long Number)> { await ShownAsync(editor, form) };
        await SaveVersionAsync(client, form, EDITED);
        await PublishAsync(client, form);
        var afterFirst = await SavedNumbersAsync(host.Services, form);
        shown.Add(await ShownAsync(editor, form));
        using var response = await editor.PostAsJsonAsync($"{form}/submissions", new { isComplete = true, jsonData = """{"q":"a"}""" }, Cancellation);
        response.EnsureSuccessStatusCode();
        await PatchLiveAsync(editor, form, PUBLISHED);
        shown.Add(await ShownAsync(editor, form));

        // Act
        await SaveVersionAsync(client, form, WARNED.Replace("missingWidget", "text", StringComparison.Ordinal));
        await PublishAsync(client, form);

        // Assert
        shown.Add(await ShownAsync(editor, form));
        Assert.Equal([1L, 2L, 3L, 4L], shown.Select(s => s.Number));
        var stored = await SavedNumbersAsync(host.Services, form);
        Assert.Equal(shown.ToDictionary(s => s.Id, s => (long?)s.Number), stored);
        Assert.All(afterFirst, first => Assert.Equal(first.Value, stored[first.Key]));
    }

    [Fact]
    public async Task Publishing_numbers_versions_in_creation_order_and_leaves_stray_drafts_and_deleted_rows_unnumbered()
    {
        // Arrange: legacy rows around the live one, two of them saved at the same moment.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        var start = DateTime.UtcNow.AddDays(-1);
        var oldest = await AddLegacyAsync((host.Services, form), start);
        var stray = await AddLegacyAsync((host.Services, form), start.AddMinutes(1), LegacyKind.Draft);
        var boundDraft = await AddLegacyAsync((host.Services, form), start.AddMinutes(2), LegacyKind.Draft);
        await BindDeletedResponseAsync(host.Services, form, boundDraft);
        var deleted = await AddLegacyAsync((host.Services, form), start.AddMinutes(3), LegacyKind.Deleted);
        var sameMoment = new[]
        {
            await AddLegacyAsync((host.Services, form), start.AddMinutes(4)),
            await AddLegacyAsync((host.Services, form), start.AddMinutes(4))
        }.Order().ToArray();
        var (liveId, liveNumber) = await ShownAsync(editor, form);

        // Act
        await SaveVersionAsync(client, form, EDITED);
        await PublishAsync(client, form);

        // Assert
        var stored = await SavedNumbersAsync(host.Services, form);
        Assert.Equal(5, liveNumber);
        Assert.Equal([1L, 2L, 3L, 4L, 5L],
            [stored[Key(oldest)], stored[Key(boundDraft)], stored[Key(sameMoment[0])], stored[Key(sameMoment[1])], stored[liveId]]);
        Assert.Null(stored[Key(stray)]);
        Assert.Null(stored[Key(deleted)]);
        Assert.Equal(6, (await ShownAsync(editor, form)).Number);
    }

    [Fact]
    public async Task A_stray_made_a_version_after_the_next_number_was_taken_goes_after_the_highest()
    {
        // Arrange: a stray draft sits before published version 2, then the by-id route makes it a version.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        var stray = await AddLegacyAsync((host.Services, form), DateTime.UtcNow, LegacyKind.Draft);
        var (firstId, _) = await ShownAsync(editor, form);
        await SaveVersionAsync(client, form, EDITED);
        await PublishAsync(client, form);
        using var flipped = await editor.PatchAsJsonAsync($"{form}/definitions/{Key(stray)}", new { isDraft = false }, Cancellation);
        flipped.EnsureSuccessStatusCode();

        // Act
        await SaveVersionAsync(client, form, PUBLISHED);
        await PublishAsync(client, form);

        // Assert
        var stored = await SavedNumbersAsync(host.Services, form);
        Assert.Equal(1, stored[firstId]);
        Assert.Equal(3, stored[Key(stray)]);
        Assert.Equal(4, (await ShownAsync(editor, form)).Number);
        Assert.Equal([1L, 2L, 3L, 4L], stored.Values.Order());
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    public async Task A_by_id_save_that_read_before_the_numbering_keeps_the_stored_number(string method)
    {
        // Arrange: the by-id save reads the live legacy row, then a publication numbers it before the save writes.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var (legacyId, _) = await ShownAsync(editor, form);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAt(LegacySave());
        using var request = new HttpRequestMessage(new HttpMethod(method), $"{form}/definitions/{legacyId}")
        {
            Content = JsonContent.Create(new { isDraft = false, jsonData = WARNED })
        };
        var save = client.SendAsync(request, Cancellation);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        // Act
        await PublishAsync(client, form);
        var numbered = await SavedNumbersAsync(host.Services, form);
        pause.Release();
        using var saved = await save;

        // Assert
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(1, numbered[legacyId]);
        Assert.Equal(numbered, await SavedNumbersAsync(host.Services, form));
        var row = await editor.GetFromJsonAsync<JsonElement>($"{form}/definitions/{legacyId}", Cancellation);
        Assert.Contains("missingWidget", row.GetProperty("jsonData").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_publish_never_runs_beside_the_numbering_and_a_later_one_changes_no_number()
    {
        // Arrange: hold the first live commit while it has numbered the form but not committed.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await AddLegacyAsync((host.Services, form), DateTime.UtcNow.AddDays(-1));
        await SaveVersionAsync(client, form, EDITED);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAtCommitAfter(LiveRowLock());
        using var accepted = await StartAsync(client, form);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        // Act
        var second = StartAsync(client, form);
        await Task.WhenAny(second, Task.Delay(TimeSpan.FromSeconds(1), Cancellation));
        var admittedMeanwhile = second.IsCompleted && (await second).IsSuccessStatusCode;
        pause.Release();
        using var waited = await second;
        await PollAsync(client, accepted.Headers.Location!);
        var numbered = await SavedNumbersAsync(host.Services, form);
        // The second start is refused, or admitted once the first publication ended.
        using var retried = waited.IsSuccessStatusCode ? null : await StartAsync(client, form);
        var outcome = await PollAsync(client, (retried ?? waited).Headers.Location!);

        // Assert
        Assert.False(admittedMeanwhile, "A second publication was admitted while the first held the form.");
        Assert.Equal("unchanged", outcome.GetProperty("outcome").GetString());
        Assert.Equal([1L, 2L, 3L], numbered.Values.Order());
        Assert.Equal(numbered, await SavedNumbersAsync(host.Services, form));
    }

    [Fact]
    public async Task A_draft_save_that_counts_the_live_number_while_the_form_is_numbered_still_answers_it()
    {
        // Arrange: the live version shows 2. The save has read it unnumbered and is about to look for an earlier stored number.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await AddLegacyAsync((host.Services, form), DateTime.UtcNow.AddDays(-1));
        await SaveVersionAsync(client, form, EDITED);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAt(LastStoredRead());
        var save = client.PutAsJsonAsync($"{form}/draft", new { jsonData = PUBLISHED }, Cancellation);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        using var publisher = ClientAs(host, editor);
        using var head = await publisher.GetAsync($"{form}/draft", Cancellation);
        publisher.DefaultRequestHeaders.IfMatch.Add(head.Headers.ETag!);

        // Act
        await PublishAsync(publisher, form);
        pause.Release();
        using var saved = await save;

        // Assert
        var draft = await saved.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal("2", draft.GetProperty("activeNumber").ToString());
    }

    [Fact]
    public async Task A_form_with_more_versions_than_one_statement_holds_is_numbered_whole()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        const int older = DefinitionNumbering.ROWS_PER_STATEMENT + 1;
        var (liveId, _) = await ShownAsync(editor, form);
        await AddLegacyRowsAsync((host.Services, form), DateTime.UtcNow.AddDays(-1), (LegacyKind.Version, older));

        // Act
        await SaveVersionAsync(client, form, EDITED);
        await PublishAsync(client, form);

        // Assert
        var stored = await SavedNumbersAsync(host.Services, form);
        Assert.Equal(older + 1, stored[liveId]);
        Assert.Equal(Enumerable.Range(1, older).Append(older + 2).Select(n => (long?)n),
            stored.Where(row => row.Key != liveId).OrderBy(row => long.Parse(row.Key, System.Globalization.CultureInfo.InvariantCulture)).Select(row => row.Value));
    }

    [Fact]
    public async Task A_submission_that_meets_the_numbering_waits_and_both_finish()
    {
        // Arrange: the commit holds the form and its unnumbered rows, and is about to number them.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAt(NumberingWrite());
        using var accepted = await StartAsync(client, form);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        // Act
        var submit = editor.PostAsJsonAsync($"{form}/submissions", new { isComplete = true, jsonData = """{"q":"a"}""" }, Cancellation);
        await Task.Delay(TimeSpan.FromSeconds(1), Cancellation);
        var submitWaited = !submit.IsCompleted;
        pause.Release();
        using var submitted = await submit;
        var outcome = await PollAsync(client, accepted.Headers.Location!);

        // Assert
        Assert.True(submitWaited, "The submission finished while the commit held the form's rows.");
        Assert.Equal(HttpStatusCode.Created, submitted.StatusCode);
        Assert.Equal("published", outcome.GetProperty("outcome").GetString());
        Assert.Equal([1L, 2L], (await SavedNumbersAsync(host.Services, form)).Values.Order());
    }

    [Fact]
    public async Task Numbering_a_version_that_already_has_a_number_fails_and_keeps_it()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var (id, _) = await ShownAsync(editor, form);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var definitionId = long.Parse(id, System.Globalization.CultureInfo.InvariantCulture);
        await DefinitionNumbering.StoreAsync(db, [new(definitionId, 1)], Cancellation);

        // Act
        var again = () => DefinitionNumbering.StoreAsync(db, [new(definitionId, 7)], Cancellation);

        // Assert
        await again.Should().ThrowAsync<InvalidOperationException>();
        Assert.Equal(1, (await SavedNumbersAsync(fixture.Factory.Services, form))[id]);
    }

    [GeneratedRegex("""UPDATE (?:d|"FormDefinitions" d) SET""")]
    private static partial Regex NumberingWrite();

    [GeneratedRegex("""^SELECT[^;]*ORDER BY [^;]*Number["\]] DESC""")]
    private static partial Regex LastStoredRead();

    private static async Task PublishAsync(HttpClient client, string form)
    {
        using var accepted = await StartAsync(client, form);
        await AcceptedAsync(accepted);
        Assert.Equal("published", (await PollAsync(client, accepted.Headers.Location!)).GetProperty("outcome").GetString());
    }

    /// <summary>The live definition's id and the number a form read shows for it.</summary>
    private static async Task<(string Id, long Number)> ShownAsync(HttpClient client, string form)
    {
        var read = await client.GetFromJsonAsync<JsonElement>(form, Cancellation);
        var live = await client.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        return (live.GetProperty("id").GetString()!, long.Parse(read.GetProperty("activeNumber").ToString(), System.Globalization.CultureInfo.InvariantCulture));
    }

    private static string Key(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<Dictionary<string, long?>> SavedNumbersAsync(IServiceProvider services, string form)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.FormDefinitions.IgnoreQueryFilters().Where(d => d.FormId == FormId(form))
            .ToDictionaryAsync(d => Key(d.Id), d => d.Number, Cancellation);
    }

    private enum LegacyKind { Version, Draft, Deleted }

    private static Task<long> AddLegacyAsync((IServiceProvider Services, string Form) target, DateTime at, LegacyKind kind = LegacyKind.Version) =>
        AddLegacyRowsAsync(target, at, (kind, 1));

    /// <summary>Adds unnumbered definitions that are not live, all created at <paramref name="at"/>; returns the last one's id.</summary>
    private static async Task<long> AddLegacyRowsAsync((IServiceProvider Services, string Form) target, DateTime at,
        (LegacyKind Kind, int Count) added)
    {
        using var scope = target.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = await db.Forms.SingleAsync(f => f.Id == FormId(target.Form), Cancellation);
        var rows = Enumerable.Range(0, added.Count).Select(_ => new FormDefinition(owner.TenantId, added.Kind == LegacyKind.Draft, PUBLISHED)).ToList();
        foreach (var row in rows)
        {
            db.Add(row).Property(d => d.FormId).CurrentValue = owner.Id;
        }
        await db.SaveChangesAsync(Cancellation);
        var ids = rows.Select(r => r.Id).ToList();
        await db.FormDefinitions.Where(d => ids.Contains(d.Id)).ExecuteUpdateAsync(set => set
            .SetProperty(d => d.CreatedAt, at).SetProperty(d => d.IsDeleted, added.Kind == LegacyKind.Deleted), Cancellation);
        return ids[^1];
    }

    private static async Task BindDeletedResponseAsync(IServiceProvider services, string form, long definitionId)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenant = await db.Forms.Where(f => f.Id == FormId(form)).Select(f => f.TenantId).SingleAsync(Cancellation);
        var response = Submission.Create(new SubmissionCreateArgs(tenant, FormId(form), definitionId, "{}"));
        db.Add(response);
        await db.SaveChangesAsync(Cancellation);
        await db.Submissions.Where(s => s.Id == response.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.IsDeleted, true), Cancellation);
    }
}
