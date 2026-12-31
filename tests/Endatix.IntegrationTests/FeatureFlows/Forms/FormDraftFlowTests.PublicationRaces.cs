using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Config.AppEntities;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Infrastructure.Features.FormPublications;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

/// <summary>Forced interleavings of the publication lock, its commit acknowledgement, and the writers it does not order.</summary>
public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task A_start_waiting_past_the_lock_timeout_is_busy_and_admits_nothing()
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
        using var publish = await StartAsync(client, form);
        using var check = await StartCheckAsync(client, form);

        // Assert
        foreach (var busy in new[] { publish, check })
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, busy.StatusCode);
            Assert.NotNull(busy.Headers.RetryAfter);
            var problem = await busy.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
            Assert.Equal("publication_busy", problem.GetProperty("errorCode").GetString());
        }
        await held.RollbackAsync(Cancellation);
        Assert.Equal(0, await db.FormPublications.CountAsync(p => p.FormId == FormId(form), Cancellation));
    }

    [Theory]
    [InlineData("queued", false)]
    [InlineData("published", false)]
    [InlineData("queued", true)]
    [InlineData("published", true)]
    public async Task A_lost_commit_acknowledgement_still_publishes_one_version_and_one_event(string status, bool jobs)
    {
        // Arrange: the admission ("queued") or the live commit ("published") commits, then its acknowledgement is lost.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var fault = new LostAcknowledgement(status);
        await using var host = PublicationHost(jobs).WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.ConfigureDbContext<AppDbContext>((_, options) => EnableRetries(options).AddInterceptors(fault))));
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);

        // Act
        using var accepted = await StartAsync(client, form);
        await AcceptedAsync(accepted);
        var outcome = await FinishAsync((host.Services, jobs), client, accepted.Headers.Location!);

        // Assert
        Assert.Equal(1, fault.Lost);
        Assert.Equal("completed", outcome.GetProperty("status").GetString());
        Assert.Equal("published", outcome.GetProperty("outcome").GetString());
        Assert.Equal(2, await DefinitionCountAsync(host.Services, form));
        Assert.Single(await DefinitionEventsAsync(host.Services, form));
    }

    [Fact]
    public async Task A_legacy_writer_and_a_submission_wait_for_the_commit_and_no_number_repeats()
    {
        // Arrange: hold the live commit after it locked and compared the form and its live version, before it writes either.
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        var legacy = (await editor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation)).GetProperty("id").GetString();
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        var gate = host.Services.GetRequiredService<AppCommandGate>();
        using var pause = gate.PauseAt(HighestNumberRead());
        using var accepted = await StartAsync(client, form);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        // Act
        // The edit is held at its write, so it has read the live version before the commit replaces it.
        using var writing = gate.PauseAt(LegacySave());
        var edit = client.PutAsJsonAsync($"{form}/definitions/{legacy}", new { isDraft = false, jsonData = PUBLISHED }, Cancellation);
        await writing.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        writing.Release();
        var submit = editor.PostAsJsonAsync($"{form}/submissions", new { isComplete = false, jsonData = """{"q":"a"}""" }, Cancellation);
        await Task.Delay(TimeSpan.FromSeconds(1), Cancellation);
        var editWaited = !edit.IsCompleted;
        var submitWaited = !submit.IsCompleted;
        pause.Release();
        using var edited = await edit;
        using var submitted = await submit;
        var outcome = await PollAsync(client, accepted.Headers.Location!);

        // Assert
        Assert.True(editWaited, "The legacy edit finished while the commit held the form's rows.");
        Assert.True(submitWaited, "The submission finished while the commit held the form's rows.");
        // The edit read the version that was live, and the commit replaced it.
        Assert.Equal(HttpStatusCode.Conflict, edited.StatusCode);
        Assert.True(submitted.IsSuccessStatusCode);
        Assert.Equal("published", outcome.GetProperty("outcome").GetString());
        Assert.Equal("2", outcome.GetProperty("definitionNumber").GetString());
        var numbers = await StoredNumbersAsync(host.Services, form);
        Assert.Equal([1L, 2L], numbers.Order());
        var live = await editor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        Assert.Equal(outcome.GetProperty("definitionId").GetString(), live.GetProperty("id").GetString());
    }

    [Theory]
    [InlineData("active-put")]
    [InlineData("active-patch")]
    [InlineData("new-definition")]
    [InlineData("form-put")]
    [InlineData("form-patch")]
    [InlineData("by-id-put")]
    [InlineData("by-id-patch")]
    public async Task A_legacy_save_that_read_before_the_commit_never_moves_the_live_pointer_back(string writer)
    {
        // Arrange: the legacy request reads the form, then the live commit lands before it saves.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        var first = await LiveIdAsync(editor, form);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAt(LegacySave());
        var save = LegacySaveAsync(client, (form, first), writer);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        // Act
        using var accepted = await StartAsync(client, form);
        var outcome = await PollAsync(client, accepted.Headers.Location!);
        pause.Release();
        using var saved = await save;

        // Assert
        Assert.Equal("published", outcome.GetProperty("outcome").GetString());
        Assert.Equal(HttpStatusCode.Conflict, saved.StatusCode);
        var live = await editor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        Assert.Equal(outcome.GetProperty("definitionId").GetString(), live.GetProperty("id").GetString());
        await AssertLiveAsync(editor, form, EDITED);
    }

    [Theory]
    [InlineData("by-id-put")]
    [InlineData("by-id-patch")]
    public async Task A_by_id_write_during_the_first_commit_waits_for_it_and_conflicts(string writer)
    {
        // Arrange: hold the first live commit after it locked the form and its never-published version, before it writes.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        var first = await LiveIdAsync(editor, form);
        var gate = host.Services.GetRequiredService<AppCommandGate>();
        using var pause = gate.PauseAt(HighestNumberRead());
        using var accepted = await StartAsync(client, form);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        // Act: hold the write at the form read that follows its read of the version. It must have the version as it was
        // before the commit: SQL Server holds that form read until the commit ends, PostgreSQL holds the later update.
        using var writing = gate.PauseAt(FormRead());
        var edit = LegacySaveAsync(client, (form, first), writer);
        await writing.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        writing.Release();
        await Task.Delay(TimeSpan.FromSeconds(1), Cancellation);
        var editWaited = !edit.IsCompleted;
        pause.Release();
        using var edited = await edit;
        var outcome = await PollAsync(client, accepted.Headers.Location!);

        // Assert
        Assert.True(editWaited, "The write finished while the commit held the version's row.");
        Assert.Equal(HttpStatusCode.Conflict, edited.StatusCode);
        Assert.Equal("published", outcome.GetProperty("outcome").GetString());
        await AssertLiveAsync(editor, form, EDITED);
        Assert.Equal([1L], await StoredNumbersAsync(host.Services, form));
    }

    [Fact]
    public async Task Overlapping_edits_of_a_never_published_version_both_succeed()
    {
        // Arrange: hold one edit after it read the version, and let another one save.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        var first = await LiveIdAsync(editor, form);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAt(LegacySave());
        var held = LegacySaveAsync(client, (form, first), "by-id-patch");
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);

        // Act
        using var other = await LegacySaveAsync(client, (form, first), "by-id-patch");
        pause.Release();
        using var late = await held;

        // Assert
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Equal(HttpStatusCode.OK, late.StatusCode);
    }

    [Theory]
    [InlineData("by-id-patch")]
    [InlineData("active-patch")]
    public async Task A_save_read_before_an_in_place_publish_conflicts_and_leaves_the_form_published(string writer)
    {
        // Arrange: hold an edit after it read the never-published version, and let a write publish that version in place.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        var first = await LiveIdAsync(editor, form);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAt(LegacySave());
        // The held edit changes the JSON: one that changes nothing writes no version row, so it has nothing to refuse.
        var target = writer == "by-id-patch" ? $"{form}/definitions/{first}" : $"{form}/definition";
        var held = client.PatchAsJsonAsync(target, new { jsonData = EDITED }, Cancellation);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        using var published = await LegacySaveAsync(client, (form, first), "by-id-put");

        // Act
        pause.Release();
        using var late = await held;

        // Assert
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        var version = await editor.GetFromJsonAsync<JsonElement>($"{form}/definitions/{first}", Cancellation);
        Assert.False(version.GetProperty("isDraft").GetBoolean());
        Assert.DoesNotContain("Edited", version.GetProperty("jsonData").GetString());
        var saved = await editor.GetFromJsonAsync<JsonElement>(form, Cancellation);
        Assert.Equal("1", saved.GetProperty("activeNumber").ToString());
    }

    [Fact]
    public async Task A_save_read_before_a_first_publish_that_adds_a_version_conflicts()
    {
        // Arrange: hold an edit after it read the never-published version, and publish the form with a new version.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        var first = await LiveIdAsync(editor, form);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAt(LegacySave());
        var held = client.PatchAsJsonAsync($"{form}/definitions/{first}", new { jsonData = EDITED }, Cancellation);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        using var published = await LegacySaveAsync(client, (form, first), "new-definition");

        // Act
        pause.Release();
        using var late = await held;

        // Assert
        Assert.Equal(HttpStatusCode.Created, published.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        await AssertLiveAsync(editor, form, PUBLISHED);
    }

    [Fact]
    public async Task A_version_zero_publication_never_overwrites_a_legacy_edit_made_after_admission()
    {
        // Arrange: admit at version zero with the jobs stopped, then edit the live legacy row in place.
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, editor);
        await ObserveBaselineAsync(client, form);
        using var accepted = await StartAsync(client, form, new { note = "Frozen at zero" });
        await AcceptedAsync(accepted);
        await PatchLiveAsync(editor, form, EDITED);

        // Act
        var outcome = await FinishAsync((host.Services, true), client, accepted.Headers.Location!);

        // Assert
        Assert.Equal("failed", outcome.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, outcome.GetProperty("committedAt").ValueKind);
        await AssertLiveAsync(editor, form, EDITED);
        Assert.Equal(1, await DefinitionCountAsync(host.Services, form));
    }

    [Fact]
    public async Task Another_tenant_cannot_read_a_publication_or_its_latest_check()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var owner = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var other = await world.AsAsync(TestPersona.Creator, tenantIndex: 1, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(owner);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, owner);
        await SaveVersionAsync(client, form, EDITED);
        using var started = await StartCheckAsync(client, form);
        await PollAsync(client, started.Headers.Location!);
        using var stranger = ClientAs(host, other);
        stranger.DefaultRequestHeaders.IfMatch.Add(client.DefaultRequestHeaders.IfMatch.Single());

        // Act
        using var status = await stranger.GetAsync(started.Headers.Location!, Cancellation);
        using var latest = await stranger.GetAsync($"{form}/publications/latest-check", Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, status.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, latest.StatusCode);
    }

    [Fact]
    public async Task A_legacy_version_after_a_published_one_takes_the_next_number_and_publishing_its_content_passes_it()
    {
        // Arrange: publish version 2, bind a response to it, then let a legacy PATCH add an unnumbered version.
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var first = await StartAsync(client, form);
        Assert.Equal("2", (await PollAsync(client, first.Headers.Location!)).GetProperty("definitionNumber").GetString());
        using var response = await editor.PostAsJsonAsync($"{form}/submissions", new { isComplete = true, jsonData = """{"q":"a"}""" }, Cancellation);
        response.EnsureSuccessStatusCode();
        await PatchLiveAsync(editor, form, PUBLISHED);

        // Act
        var legacy = await editor.GetFromJsonAsync<JsonElement>(form, Cancellation);
        var legacyDraft = await editor.GetFromJsonAsync<JsonElement>(form + "/draft", Cancellation);
        var savedDraft = await SaveVersionAsync(client, form, PUBLISHED);
        using var same = await StartAsync(client, form);
        var locked = await PollAsync(client, same.Headers.Location!);

        // Assert: the legacy row reads as 3; publishing its content still inserts version 4, which the next form read shows.
        Assert.Equal("3", legacy.GetProperty("activeNumber").ToString());
        Assert.Equal("3", legacyDraft.GetProperty("activeNumber").ToString());
        Assert.Equal("3", savedDraft.GetProperty("activeNumber").ToString());
        Assert.Equal("published", locked.GetProperty("outcome").GetString());
        Assert.Equal("4", locked.GetProperty("definitionNumber").GetString());
        var after = await editor.GetFromJsonAsync<JsonElement>(form, Cancellation);
        Assert.Equal("4", after.GetProperty("activeNumber").ToString());
        Assert.Equal("4", (await editor.GetFromJsonAsync<JsonElement>(form + "/draft", Cancellation)).GetProperty("activeNumber").ToString());
    }

    [Fact]
    [Trait("DbSpecific", "SqlServer")]
    public async Task The_sweep_never_deadlocks_with_a_live_commit()
    {
        // Arrange: a writer holds the form, as the live commit does, and has yet to write the publication.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: true);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var accepted = await StartAsync(client, form);
        await AcceptedAsync(accepted);
        using var scope = host.Services.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await writer.Database.BeginTransactionAsync(Cancellation);
        await writer.Database.ExecuteSqlInterpolatedAsync($"UPDATE Forms SET Revision=Revision+1 WHERE Id={FormId(form)}", Cancellation);
        using var sweepScope = fixture.Factory.Services.CreateScope();
        var sweepDb = sweepScope.ServiceProvider.GetRequiredService<AppDbContext>();
        await sweepDb.Database.OpenConnectionAsync(Cancellation);
        var sweepSession = await SqlSessionAsync(sweepDb);

        // Act: the sweep reaches the held form, then the writer writes the publication.
        var sweep = ActivatorUtilities.CreateInstance<PublicationSweep>(sweepScope.ServiceProvider, sweepDb).SweepAsync(Cancellation);
        await WaitForBlockedWriterAsync(host.Services, sweepSession, await SqlSessionAsync(writer));
        await writer.Database.ExecuteSqlInterpolatedAsync($"UPDATE FormPublications SET Status='checking' WHERE FormId={FormId(form)}", Cancellation);
        await transaction.RollbackAsync(Cancellation);

        // Assert
        await sweep;
    }

    [Fact]
    [Trait("DbSpecific", "SqlServer")]
    public async Task The_busy_lookup_leaves_no_lock_timeout_on_its_pooled_connection()
    {
        // Arrange
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.OpenConnectionAsync(Cancellation);
        var before = await LockTimeoutAsync(db);

        // Act
        await db.Database.SqlQueryRaw<long>(PublicationRequests.OPEN_PUBLICATION_SQL_SERVER, 1L, 1L).ToListAsync(Cancellation);

        // Assert
        Assert.Equal(before, await LockTimeoutAsync(db));
        Assert.Equal(-1, before);
    }

    private static Task<int> LockTimeoutAsync(AppDbContext db) =>
        db.Database.SqlQuery<int>($"SELECT CAST(@@LOCK_TIMEOUT AS int) AS Value").SingleAsync(Cancellation);

    private static async Task<string> LiveIdAsync(HttpClient editor, string form) =>
        (await editor.GetFromJsonAsync<JsonElement>(form, Cancellation)).GetProperty("activeDefinitionId").GetString()!;

    private static async Task<int> DefinitionCountAsync(IServiceProvider services, string form)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.FormDefinitions.IgnoreQueryFilters().CountAsync(d => d.FormId == FormId(form), Cancellation);
    }

    private static async Task<List<long>> StoredNumbersAsync(IServiceProvider services, string form)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.FormDefinitions.IgnoreQueryFilters().Where(d => d.FormId == FormId(form) && d.Number != null)
            .Select(d => d.Number!.Value).ToListAsync(Cancellation);
    }

    /// <summary>Throws after the first transaction that wrote a publication in <paramref name="status"/> committed, as a
    /// connection lost between COMMIT and its acknowledgement would.</summary>
    private static Task<HttpResponseMessage> LegacySaveAsync(HttpClient client, (string Form, string DefinitionId) target, string writer) => writer switch
    {
        "by-id-put" => client.PutAsJsonAsync($"{target.Form}/definitions/{target.DefinitionId}", new { isDraft = false, jsonData = PUBLISHED }, Cancellation),
        "by-id-patch" => client.PatchAsJsonAsync($"{target.Form}/definitions/{target.DefinitionId}", new { jsonData = PUBLISHED }, Cancellation),
        "active-put" => client.PutAsJsonAsync($"{target.Form}/definition", new { isDraft = false, jsonData = PUBLISHED }, Cancellation),
        "active-patch" => client.PatchAsJsonAsync($"{target.Form}/definition", new { jsonData = PUBLISHED }, Cancellation),
        "new-definition" => client.PostAsJsonAsync($"{target.Form}/definitions", new { isDraft = false, jsonData = PUBLISHED }, Cancellation),
        "form-put" => client.PutAsJsonAsync(target.Form, new { name = "Renamed", isEnabled = true }, Cancellation),
        _ => client.PatchAsJsonAsync(target.Form, new { name = "Renamed" }, Cancellation),
    };

    private sealed class LostAcknowledgement(string status) : DbTransactionInterceptor
    {
        private int _lost;
        internal int Lost => _lost;

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            var written = eventData.Context?.ChangeTracker.Entries<FormPublication>().Any(e => e.Entity.Status == status &&
                (status != "published" || e.Property<DateTime?>(FormPublicationConfiguration.CLAIM_UNTIL).CurrentValue is null)) == true;
            if (written && Interlocked.CompareExchange(ref _lost, 1, 0) == 0)
            {
                throw new TimeoutException("The database commit acknowledgement was lost.");
            }
            return Task.CompletedTask;
        }
    }
}
