using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Repositories;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>The live version's number: one past the form's highest until a publication stores it. Older versions get none.</summary>
public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task Publishing_stores_the_number_each_live_version_showed_and_never_changes_a_stored_one()
    {
        // Arrange: create (shows 1), publish, bind a response, then save by the old route (shows 3).
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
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
        await PublishOverLiveChangeAsync(client, form);

        // Assert
        shown.Add(await ShownAsync(editor, form));
        Assert.Equal([1L, 2L, 3L, 4L], shown.Select(s => s.Number));
        var stored = await SavedNumbersAsync(host.Services, form);
        Assert.Equal(shown.ToDictionary(s => s.Id, s => (long?)s.Number), stored);
        Assert.All(afterFirst, first => Assert.Equal(first.Value, stored[first.Key]));
    }

    [Fact]
    public async Task A_new_form_has_no_version_number_until_its_first_publish_makes_version_1()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        var created = await LiveIdAsync();

        // Act
        var saved = await SaveVersionAsync(client, form, EDITED);
        var before = await NumbersReadAsync();
        var comparison = await editor.GetFromJsonAsync<JsonElement>(form + DIFF, Cancellation);
        await PublishAsync(client, form);
        var afterFirst = await NumbersReadAsync();
        var firstId = await LiveIdAsync();
        await SaveVersionAsync(client, form, PUBLISHED);
        await PublishAsync(client, form);
        var afterSecond = await NumbersReadAsync();
        var secondId = await LiveIdAsync();

        // Assert: the form, its draft and its comparison agree, and the version it was created with is never numbered.
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("activeNumber").ValueKind);
        Assert.Equal(["", "", ""], before);
        Assert.Equal(0, comparison.GetProperty("changes").GetArrayLength());
        Assert.Equal(["1", "1", "1"], afterFirst);
        Assert.Equal(["2", "2", "2"], afterSecond);
        Assert.Equal(new Dictionary<string, long?> { [created] = null, [firstId] = 1, [secondId] = 2 }, await SavedNumbersAsync(host.Services, form));

        async Task<string> LiveIdAsync()
        {
            var read = await editor.GetFromJsonAsync<JsonElement>(form, Cancellation);
            return read.GetProperty("activeDefinitionId").GetString()!;
        }

        async Task<string[]> NumbersReadAsync()
        {
            var read = await editor.GetFromJsonAsync<JsonElement>(form, Cancellation);
            var draft = await editor.GetFromJsonAsync<JsonElement>($"{form}/draft", Cancellation);
            var diff = await editor.GetFromJsonAsync<JsonElement>(form + DIFF, Cancellation);
            return [read.GetProperty("activeNumber").ToString(), draft.GetProperty("activeNumber").ToString(), diff.GetProperty("publishedNumber").ToString()];
        }
    }

    [Fact]
    public async Task A_form_first_published_by_an_earlier_canary_keeps_its_numbers_and_goes_on_from_them()
    {
        // Arrange: an earlier 0.9.6 build stored 1 on the version the form was created with, so its first publish made 2.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        var createdId = Assert.Single(await SavedNumbersAsync(host.Services, form)).Key;
        await StoreNumberAsync(host.Services, createdId, 1);
        await SaveVersionAsync(client, form, EDITED);
        await PublishAsync(client, form);
        var (canaryId, canary) = await ShownAsync(editor, form);

        // Act
        await SaveVersionAsync(client, form, PUBLISHED);
        await PublishAsync(client, form);

        // Assert
        var (nextId, next) = await ShownAsync(editor, form);
        Assert.Equal((2L, 3L), (canary, next));
        Assert.Equal(new Dictionary<string, long?> { [createdId] = 1, [canaryId] = 2, [nextId] = 3 }, await SavedNumbersAsync(host.Services, form));
    }

    [Fact]
    public async Task A_form_from_before_publishing_stays_live_as_version_1_and_its_older_versions_are_never_numbered()
    {
        // Arrange: a live version behind older saves: one answered, one a draft, one deleted.
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await PublicFormAsync(admin);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, admin);
        await UnmarkAsync(host.Services, form);
        var older = await AddOlderSavesAsync((host.Services, form));
        var response = await AddResponseAsync(host.Services, form, older[0]);
        var (liveId, _) = await ShownAsync(admin, form);
        using var respondent = host.CreateClient();

        // Act
        var served = await respondent.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        await AssertFormReadsAsync(client, form, false);
        await AssertPublishedAsync(client, form, published: true);
        var before = await SavedNumbersAsync(host.Services, form);
        await SaveVersionAsync(client, form, EDITED);
        await PublishAsync(client, form);
        var (secondId, second) = await ShownAsync(admin, form);
        await SaveVersionAsync(client, form, PUBLISHED);
        await PublishAsync(client, form);

        // Assert
        var (thirdId, third) = await ShownAsync(admin, form);
        Assert.Equal(liveId, served.GetProperty("id").GetString());
        Assert.All(before.Values, Assert.Null);
        Assert.Equal((2L, 3L), (second, third));
        var expected = older.ToDictionary(Key, _ => (long?)null);
        (expected[liveId], expected[secondId], expected[thirdId]) = (1, 2, 3);
        Assert.Equal(expected, await SavedNumbersAsync(host.Services, form));
        await AssertBoundAndReadableAsync(admin, form, (response, older[0]));
    }

    /// <summary>Removes the mark of a new form, which a form from before publishing does not have.</summary>
    private static async Task UnmarkAsync(IServiceProvider services, string form)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.FormDefinitions.IgnoreQueryFilters().Where(row => row.FormId == FormId(form))
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Source, (string?)null), Cancellation);
    }

    private static async Task<long[]> AddOlderSavesAsync((IServiceProvider Services, string Form) target)
    {
        var start = DateTime.UtcNow.AddDays(-1);
        return
        [
            await AddLegacyAsync(target, start),
            await AddLegacyAsync(target, start.AddMinutes(1)),
            await AddLegacyAsync(target, start.AddMinutes(2), LegacyKind.Draft),
            await AddLegacyAsync(target, start.AddMinutes(3), LegacyKind.Deleted)
        ];
    }

    private static async Task AssertBoundAndReadableAsync(HttpClient client, string form, (long Response, long Version) bound)
    {
        var response = await client.GetFromJsonAsync<JsonElement>($"{form}/submissions/{bound.Response}", Cancellation);
        Assert.Equal(Key(bound.Version), response.GetProperty("formDefinitionId").GetString());
        var version = await client.GetFromJsonAsync<JsonElement>($"{form}/definitions/{bound.Version}", Cancellation);
        Assert.Equal(Key(bound.Version), version.GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_deleted_versions_number_is_never_used_again()
    {
        // Arrange: a legacy save replaces published version 2, which is then deleted.
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        await PublishAsync(client, form);
        using var response = await editor.PostAsJsonAsync($"{form}/submissions", new { isComplete = true, jsonData = """{"q":"a"}""" }, Cancellation);
        response.EnsureSuccessStatusCode();
        await PatchLiveAsync(editor, form, PUBLISHED);
        await DeleteVersionAsync(host.Services, form, 2);
        var (legacyId, _) = await ShownAsync(editor, form);

        // Act
        await AssertMixedWriterNumberAsync(editor, form, 3);
        await SaveVersionAsync(client, form, WARNED.Replace("missingWidget", "text", StringComparison.Ordinal));
        await PublishOverLiveChangeAsync(client, form);

        // Assert
        var stored = await SavedNumbersAsync(host.Services, form);
        Assert.Equal(3, stored[legacyId]);
        Assert.Equal([1L, 2L, 3L, 4L], stored.Values.Order());
        await AssertMixedWriterNumberAsync(editor, form, 4);
    }

    [Fact]
    public async Task An_older_draft_made_a_version_after_a_publication_stays_unnumbered()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        var stray = await AddLegacyAsync((host.Services, form), DateTime.UtcNow, LegacyKind.Draft);
        await SaveVersionAsync(client, form, EDITED);
        await PublishAsync(client, form);
        using var flipped = await editor.PatchAsJsonAsync($"{form}/definitions/{Key(stray)}", new { isDraft = false }, Cancellation);
        flipped.EnsureSuccessStatusCode();

        // Act
        await SaveVersionAsync(client, form, PUBLISHED);
        await PublishAsync(client, form);

        // Assert
        var stored = await SavedNumbersAsync(host.Services, form);
        Assert.Null(stored[Key(stray)]);
        Assert.Equal([null, 1L, 2L, 3L], stored.Values.Order());
        Assert.Equal(3, (await ShownAsync(editor, form)).Number);
    }

    [Fact]
    public async Task A_by_id_save_of_an_older_version_does_not_wait_for_a_publication()
    {
        // Arrange: hold the live commit after it locked the form and its live version.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        var older = await AddLegacyAsync((host.Services, form), DateTime.UtcNow.AddDays(-1));
        await SaveVersionAsync(client, form, EDITED);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAtCommitAfter(LiveRowLock());
        using var accepted = await StartAsync(client, form);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        // Act
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.SetCommandTimeout(TimeSpan.FromSeconds(5));
        var changed = await db.FormDefinitions.Where(d => d.Id == older)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.JsonData, EDITED), Cancellation);
        pause.Release();
        var outcome = await PollAsync(client, accepted.Headers.Location!);

        // Assert
        Assert.Equal(1, changed);
        Assert.Equal("published", outcome.GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    public async Task A_by_id_save_that_read_before_the_numbering_is_refused_and_keeps_the_stored_number(string method)
    {
        // Arrange: the by-id save reads the live legacy row, then a publication numbers it before the save writes.
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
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
        // A 200 would report a change that no respondent ever sees: the save's version is not live anymore.
        Assert.Equal(HttpStatusCode.Conflict, saved.StatusCode);
        Assert.Equal(1, numbered[legacyId]);
        Assert.Equal(numbered, await SavedNumbersAsync(host.Services, form));
        var row = await editor.GetFromJsonAsync<JsonElement>($"{form}/definitions/{legacyId}", Cancellation);
        Assert.DoesNotContain("missingWidget", row.GetProperty("jsonData").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_publish_never_runs_beside_the_numbering_and_a_later_one_changes_no_number()
    {
        // Arrange: hold the first live commit while it has numbered the form but not committed.
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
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
        Assert.Equal([null, 1L, 2L], numbered.Values.Order());
        Assert.Equal(numbered, await SavedNumbersAsync(host.Services, form));
    }

    [Fact]
    public async Task A_draft_save_that_reads_the_live_number_while_it_is_stored_still_answers_it()
    {
        // Arrange: the live version shows 1. The save is about to read the form's highest number.
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAt(HighestNumberRead());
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
        Assert.Equal("1", draft.GetProperty("activeNumber").ToString());
    }

    [Fact]
    public async Task A_submission_that_meets_the_numbering_waits_and_both_finish()
    {
        // Arrange: the commit holds the form and its live version, and is about to number it.
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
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
        var form = await LiveFormAsync(editor);
        var (id, _) = await ShownAsync(editor, form);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var definitionId = long.Parse(id, System.Globalization.CultureInfo.InvariantCulture);
        await LiveVersionNumber.StoreAsync(db, (definitionId, 1), Cancellation);

        // Act
        var again = () => LiveVersionNumber.StoreAsync(db, (definitionId, 7), Cancellation);

        // Assert
        await again.Should().ThrowAsync<InvalidOperationException>();
        Assert.Equal(1, (await SavedNumbersAsync(fixture.Factory.Services, form))[id]);
    }

    [GeneratedRegex("UPDATE \"FormDefinitions\" SET \"Number\"")]
    private static partial Regex NumberingWrite();

    [GeneratedRegex("""SELECT MAX\([^)]*Number""", RegexOptions.IgnoreCase)]
    private static partial Regex HighestNumberRead();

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

    /// <summary>Adds an unnumbered definition that is not live, created at <paramref name="at"/>, and returns its id.</summary>
    private static async Task<long> AddLegacyAsync((IServiceProvider Services, string Form) target, DateTime at, LegacyKind kind = LegacyKind.Version)
    {
        using var scope = target.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = await db.Forms.SingleAsync(f => f.Id == FormId(target.Form), Cancellation);
        var row = new FormDefinition(owner.TenantId, kind == LegacyKind.Draft, PUBLISHED);
        db.Add(row).Property(d => d.FormId).CurrentValue = owner.Id;
        await db.SaveChangesAsync(Cancellation);
        await db.FormDefinitions.Where(d => d.Id == row.Id).ExecuteUpdateAsync(set => set
            .SetProperty(d => d.CreatedAt, at).SetProperty(d => d.IsDeleted, kind == LegacyKind.Deleted), Cancellation);
        return row.Id;
    }

    /// <summary>Adds a response bound to <paramref name="definitionId"/> and returns its id.</summary>
    private static async Task<long> AddResponseAsync(IServiceProvider services, string form, long definitionId)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenant = await db.Forms.Where(f => f.Id == FormId(form)).Select(f => f.TenantId).SingleAsync(Cancellation);
        var response = Submission.Create(new SubmissionCreateArgs(tenant, FormId(form), definitionId, "{}"));
        db.Add(response);
        await db.SaveChangesAsync(Cancellation);
        return response.Id;
    }

    private static async Task StoreNumberAsync(IServiceProvider services, string definitionId, long number)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await LiveVersionNumber.StoreAsync(db, (long.Parse(definitionId, System.Globalization.CultureInfo.InvariantCulture), number), Cancellation);
    }

    private static async Task DeleteVersionAsync(IServiceProvider services, string form, long number)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var deleted = await db.FormDefinitions.Where(d => d.FormId == FormId(form) && d.Number == number)
            .ExecuteUpdateAsync(set => set.SetProperty(d => d.IsDeleted, true), Cancellation);
        Assert.Equal(1, deleted);
    }
}
