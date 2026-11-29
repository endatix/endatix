using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Events;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Jobs.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_publication_commits_only_its_frozen_version_and_one_event(bool jobs)
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => EnablePublication(b, jobs));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);

        // Act
        // Hold the Jobs scheduler stopped so a respondent can start between acceptance and commit.
        var original = await editor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        if (!jobs)
        {
            await StartPartialAsync(editor, form);
        }
        var location = await StartAndAdvanceDraftAsync(client, form);
        var work = BackgroundWork.Of(host.Services);
        if (jobs)
        {
            await StartPartialAsync(editor, form);
            await work.StartJobsAsync(Cancellation);
        }
        try
        {
            await VerifyFrozenCommitAsync(world.Services, await PollAsync(client, location));
            await VerifyPartialAsync(editor, form, original.GetProperty("id").GetString()!);
        }
        finally
        {
            if (jobs)
            {
                await work.StopAsync(CancellationToken.None);
            }
        }
    }

    private static async Task StartPartialAsync(HttpClient editor, string form)
    {
        using var partial = await editor.PostAsJsonAsync($"{form}/submissions",
            new { isComplete = false, jsonData = """{"answer":"keep"}""" }, Cancellation);
        partial.EnsureSuccessStatusCode();
    }

    private static async Task VerifyPartialAsync(HttpClient editor, string form, string original)
    {
        var submissions = await editor.GetFromJsonAsync<JsonElement>($"{form}/submissions", Cancellation);
        var kept = submissions.GetProperty("items")[0];
        Assert.Equal(original, kept.GetProperty("formDefinitionId").GetString());
        Assert.False(kept.GetProperty("isComplete").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_cancelled_check_job_releases_the_form_and_preserves_the_live_pointer(bool retries)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnablePublication(b, true);
            if (retries)
            {
                b.ConfigureTestServices(s => s.ConfigureDbContext<AppDbContext>((_, options) => EnableRetries(options)));
            }
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        using var accepted = await StartAsync(client, form);
        var started = await accepted.Content.ReadFromJsonAsync<JsonElement>(Cancellation);

        // Act
        await CancelCheckAsync(host.Services, started.GetProperty("id").GetString()!);
        var stopped = await PollAsync(client, accepted.Headers.Location!);

        // Assert
        Assert.Equal("failed", stopped.GetProperty("status").GetString());
        Assert.NotNull(stopped.GetProperty("failureReason").GetString());
        var live = await client.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        Assert.Contains("Live", live.GetProperty("jsonData").ToString());
        using var again = await StartAsync(client, form);
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
    }

    private static async Task CancelCheckAsync(IServiceProvider services, string id)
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

    [Fact]
    public async Task A_pending_publication_owns_the_slot_and_stale_or_unsupported_requests_cannot_take_it()
    {
        // Arrange — the fixture leaves Jobs stopped until a test explicitly starts them.
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => b.UseSetting("Endatix:Forms:PublicationEnabled", "true"));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;

        // Act
        using var missing = await StartAsync(client, form);
        await SaveVersionAsync(client, form, EDITED);
        using var invalid = await client.PostAsJsonAsync($"{form}/publications",
            new { partials = new { policy = "move_all" }, acknowledgedFindings = Array.Empty<string>() }, Cancellation);
        client.DefaultRequestHeaders.IfMatch.Clear();
        client.DefaultRequestHeaders.IfMatch.ParseAdd("\"0\"");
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
        await AssertBusyBeforeStaleAsync(client, form, existing.GetProperty("publicationId").GetString()!);
    }

    private static async Task AssertBusyBeforeStaleAsync(HttpClient client, string form, string publicationId)
    {
        client.DefaultRequestHeaders.IfMatch.Clear();
        client.DefaultRequestHeaders.IfMatch.ParseAdd("\"0\"");
        using var staleWhileBusy = await StartAsync(client, form);
        Assert.Equal(HttpStatusCode.Conflict, staleWhileBusy.StatusCode);
        var conflict = await staleWhileBusy.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal(publicationId, conflict.GetProperty("publicationId").GetString());
    }

    [Fact]
    public async Task A_blocking_finding_stays_refused_even_if_its_key_is_sent()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => b.UseSetting("Endatix:Forms:PublicationEnabled", "true")
            .UseSetting("Endatix:FeatureFlags:JobsModule", "false"));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, """{"elements":[{"type":"missingWidget","name":"nope"}]}""");
        var report = await CheckAsync(client, form);
        var key = report.GetProperty("findings").EnumerateArray().Single(f => f.GetProperty("blocking").GetBoolean()).GetProperty("key").GetString();

        // Act
        using var start = await client.PostAsJsonAsync($"{form}/publications",
            new { partials = new { policy = "keep_all" }, acknowledgedFindings = new[] { key } }, Cancellation);
        var refused = await PollAsync(client, start.Headers.Location!);

        // Assert
        Assert.Equal("refused", refused.GetProperty("status").GetString());
        Assert.Equal("block", refused.GetProperty("findings").GetProperty("outcome").GetString());
        var live = await client.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        Assert.Contains("Live", live.GetProperty("jsonData").ToString());
    }

    [Fact]
    public async Task A_refused_warning_can_be_acknowledged_at_the_same_draft_version_without_edit_permission()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => b.UseSetting("Endatix:Forms:PublicationEnabled", "true")
            .UseSetting("Endatix:FeatureFlags:JobsModule", "false"));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, """{"pages":[{"elements":[{"type":"text","name":"Id"}]}]}""");
        await RevokeCreatorGrantAsync(world, "forms.edit");

        // Act
        using var first = await StartAsync(client, form);
        var refused = await PollAsync(client, first.Headers.Location!);
        Assert.Equal("refused", refused.GetProperty("status").GetString());
        var keys = refused.GetProperty("findings").GetProperty("findings").EnumerateArray()
            .Where(f => f.GetProperty("requiresAck").GetBoolean()).Select(f => f.GetProperty("key").GetString()).ToArray();
        Assert.NotEmpty(keys);
        using var retry = await client.PostAsJsonAsync($"{form}/publications",
            new { partials = new { policy = "keep_all" }, acknowledgedFindings = keys }, Cancellation);
        var published = await PollAsync(client, retry.Headers.Location!);

        // Assert
        Assert.Equal("completed", published.GetProperty("status").GetString());
        Assert.Equal("published", published.GetProperty("outcome").GetString());
        Assert.Equal(2, published.GetProperty("definitionNumber").GetInt32());
        Assert.Equal("2", published.GetProperty("draftVersion").GetString());
        using var same = await StartAsync(client, form);
        var unchanged = await PollAsync(client, same.Headers.Location!);
        // This request did not acknowledge the warnings. Equal content still goes through Checking.
        Assert.Equal("refused", unchanged.GetProperty("status").GetString());
        using var accepted = await client.PostAsJsonAsync($"{form}/publications",
            new { partials = new { policy = "keep_all" }, acknowledgedFindings = keys }, Cancellation);
        var sameVersion = await PollAsync(client, accepted.Headers.Location!);
        Assert.Equal("unchanged", sameVersion.GetProperty("outcome").GetString());
        Assert.Equal(published.GetProperty("definitionId").GetString(), sameVersion.GetProperty("definitionId").GetString());
    }

    private static async Task<Uri> StartAndAdvanceDraftAsync(HttpClient client, string form)
    {
        using var accepted = await StartAsync(client, form);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), accepted.Headers.RetryAfter!.Delta);
        var queued = await accepted.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal("queued", queued.GetProperty("status").GetString());
        var location = accepted.Headers.Location!;
        Assert.Equal($"{form}/publications/{queued.GetProperty("id").GetString()}", location.OriginalString);
        await SaveVersionAsync(client, form, """{"title":"Next"}""");
        return location;
    }

    private static async Task VerifyFrozenCommitAsync(IServiceProvider services, JsonElement outcome, int revision = 2)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal("published", outcome.GetProperty("outcome").GetString());
        Assert.Equal(2, outcome.GetProperty("definitionNumber").GetInt32());
        var formId = long.Parse(outcome.GetProperty("formId").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        var form = await db.Forms.Include(f => f.ActiveDefinition).SingleAsync(f => f.Id == formId, Cancellation);
        Assert.Equal(revision, form.Revision);
        Assert.Equal(EDITED, form.ActiveDefinition!.JsonData);
        Assert.Equal(2, form.ActiveDefinition.PublishedFromDraftVersion);
        Assert.Equal(form.ActiveDefinition.Id.ToString(), outcome.GetProperty("definitionId").GetString());
        var events = await db.OutboxMessages.Where(m => m.EventType == FormDefinitionUpdatedEvent.EventTypeName)
            .Select(m => m.Payload).ToListAsync(Cancellation);
        var payload = Assert.Single(events.Select(json => JsonSerializer.Deserialize<JsonElement>(json)),
            e => e.GetProperty("formId").ToString() == formId.ToString());
        Assert.Equal("Checked", payload.GetProperty("note").GetString());
        Assert.Equal(revision.ToString(), payload.GetProperty("revision").ToString());
        Assert.Equal("2", payload.GetProperty("number").ToString());
    }

    [Fact]
    public async Task An_edit_grant_without_publish_denies_both_publication_routes()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        using var creator = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        var form = await CreateFormAsync(creator);
        await RevokeCreatorGrantAsync(world, "forms.publish");

        // Act
        using var start = await StartAsync(creator, form);
        using var poll = await creator.GetAsync($"{form}/publications/1", Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, start.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, poll.StatusCode);
    }

    private static async Task RevokeCreatorGrantAsync(IntegrationTestWorld world, params string[] permissions)
    {
        using var scope = world.Services.CreateScope();
        var identity = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var roles = identity.UserRoles.Where(row => row.UserId == world.Tenants[0].Creator.Id).Select(row => row.RoleId);
        var grants = identity.RolePermissions.Where(row => roles.Contains(row.RoleId) && row.IsActive);
        Assert.True(await grants.AnyAsync(row => row.Permission.Name == "forms.edit", Cancellation));
        Assert.True(await grants.AnyAsync(row => row.Permission.Name == "forms.publish", Cancellation));
        foreach (var permission in permissions)
        {
            (await grants.SingleAsync(row => row.Permission.Name == permission, Cancellation)).Revoke();
        }
        await identity.SaveChangesAsync(Cancellation);
    }

    private static Task<HttpResponseMessage> StartAsync(HttpClient client, string form) =>
        client.PostAsJsonAsync($"{form}/publications",
            new { partials = new { policy = "keep_all" }, acknowledgedFindings = Array.Empty<string>(), note = "Checked" }, Cancellation);

    private static async Task SaveVersionAsync(HttpClient client, string form, string json)
    {
        if (client.DefaultRequestHeaders.IfMatch.Count == 0)
        {
            await ObserveBaselineAsync(client, form);
        }
        using var saved = await client.PutAsJsonAsync($"{form}/draft", new { jsonData = json }, Cancellation);
        saved.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.IfMatch.Clear();
        client.DefaultRequestHeaders.IfMatch.Add(saved.Headers.ETag!);
    }

    private static async Task<JsonElement> PollAsync(HttpClient client, Uri location)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        patience.CancelAfter(TimeSpan.FromSeconds(40));
        while (true)
        {
            var item = await client.GetFromJsonAsync<JsonElement>(location, patience.Token);
            if (item.GetProperty("status").GetString() is "completed" or "refused" or "failed" or "checked")
            {
                return item;
            }
            await Task.Delay(100, patience.Token);
        }
    }
}
