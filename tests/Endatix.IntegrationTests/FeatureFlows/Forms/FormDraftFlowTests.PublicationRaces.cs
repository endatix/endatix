using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData("patch-form")]
    [InlineData("put-form")]
    [InlineData("delete-form")]
    public async Task A_stale_ordinary_writer_returns_a_form_conflict_and_cannot_overwrite_publication(string writer)
    {
        // Arrange: the ordinary request has already read revision 1 and is about to save.
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var ordinary = await world.AsAsync(writer == "delete-form" ? TestPersona.TenantAdmin : TestPersona.Creator,
            mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(ordinary);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = ordinary.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(publisher, form, EDITED);
        var gate = fixture.Factory.Services.GetRequiredService<AppCommandGate>();
        using var pause = gate.PauseAt(OrdinaryWrite());
        var losing = OrdinaryAsync(ordinary, form, writer);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);

        // Act: let publication finish before the other host sends its guarded UPDATE.
        using var accepted = await StartAsync(publisher, form);
        var outcome = await PollAsync(publisher, accepted.Headers.Location!);
        pause.Release();
        using var conflict = await losing;

        // Assert
        await AssertRevisionConflictAsync(conflict);
        await VerifyFrozenCommitAsync(host.Services, outcome);
        await AssertRolledBackAsync(host.Services, form);
        if (writer == "patch-form")
        {
            var fresh = await ordinary.GetFromJsonAsync<JsonElement>(form, Cancellation);
            Assert.NotEqual("Stale", fresh.GetProperty("name").GetString());
            using var retry = await OrdinaryAsync(ordinary, form, writer);
            retry.EnsureSuccessStatusCode();
            var edited = await ordinary.GetFromJsonAsync<JsonElement>(form, Cancellation);
            Assert.Equal("Stale", edited.GetProperty("name").GetString());
        }
    }

    [Theory]
    [InlineData("put-active")]
    [InlineData("patch-active")]
    [InlineData("create-definition")]
    public async Task A_legacy_publisher_defers_to_an_unfinished_operation_without_saving(string writer)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableLegacyPublishing(b);
            b.UseSetting("Endatix:FeatureFlags:JobsModule", "true");
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        using var accepted = await StartAsync(client, form);
        var operation = await accepted.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        var before = await PublicationRowsAsync(host.Services, form);

        using var refused = await OrdinaryAsync(client, form, writer);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal("publication_in_progress", problem.GetProperty("errorCode").GetString());
        Assert.Equal(operation.GetProperty("id").GetString(), problem.GetProperty("publicationId").GetString());
        Assert.Equal(before, await PublicationRowsAsync(host.Services, form));
    }

    [Fact]
    public async Task A_publication_losing_the_revision_race_reloads_and_commits_one_version_and_event()
    {
        // Arrange: pause allocation after publication read the active form and its revision.
        using var ordinary = await EditorAsync();
        var form = await CreateFormAsync(ordinary);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b => b.UseSetting("Endatix:Forms:PublicationEnabled", "true"));
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = ordinary.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(publisher, form, EDITED);
        var gate = host.Services.GetRequiredService<AppCommandGate>();
        using var started = await StartAsync(publisher, form);
        using var pause = gate.PauseAt(LiveRowLock());
        var work = BackgroundWork.Of(host.Services);
        await work.StartJobsAsync(Cancellation);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);

        // Act
        using var updated = await ordinary.PatchAsJsonAsync(form, new { name = "Ordinary winner" }, Cancellation);
        updated.EnsureSuccessStatusCode();
        pause.Release();
        var outcome = await PollAsync(publisher, started.Headers.Location!);
        await work.StopAsync(Cancellation);

        // Assert
        Assert.Equal("published", outcome.GetProperty("outcome").GetString());
        await VerifyFrozenCommitAsync(host.Services, outcome, revision: 3);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(2, await db.FormDefinitions.CountAsync(d => d.FormId == FormId(form), Cancellation));
        Assert.Equal("Ordinary winner", await db.Forms.Where(f => f.Id == FormId(form)).Select(f => f.Name).SingleAsync(Cancellation));
    }

    private static void EnableInline(IWebHostBuilder host) => EnablePublication(host, jobs: false);

    private static void EnablePublication(IWebHostBuilder host, bool jobs) => host
        .UseSetting("Endatix:Forms:PublicationEnabled", "true").UseSetting("Endatix:FeatureFlags:JobsModule", jobs.ToString());

    [Fact]
    public async Task A_publication_repeatedly_losing_the_form_revision_ends_without_a_definition_or_event()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(publisher, form, EDITED);
        var gate = host.Services.GetRequiredService<AppCommandGate>();
        using var first = gate.PauseAt(LiveRowLock());
        using var accepted = await StartAsync(publisher, form);

        // Act — arm the next attempt before releasing the preceding one.
        await ChangeWhilePausedAsync(editor, form, first);
        using var second = gate.PauseAt(LiveRowLock());
        first.Release();
        await ChangeWhilePausedAsync(editor, form, second);
        using var third = gate.PauseAt(LiveRowLock());
        second.Release();
        await ChangeWhilePausedAsync(editor, form, third);
        third.Release();
        var result = await PollAsync(publisher, accepted.Headers.Location!);

        // Assert
        Assert.Equal("failed", result.GetProperty("status").GetString());
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(4, (await db.Forms.FindAsync([FormId(form)], Cancellation))!.Revision);
        Assert.Equal(1, await db.FormDefinitions.CountAsync(d => d.FormId == FormId(form), Cancellation));
        Assert.False(await db.OutboxMessages.AnyAsync(m => m.EventType == "form.definition.updated", Cancellation));
    }

    private static async Task ChangeWhilePausedAsync(HttpClient client, string path, CommandPause pause)
    {
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);
        using var response = await client.PatchAsJsonAsync(path, new { name = $"Winner-{Guid.NewGuid():N}" }, Cancellation);
        response.EnsureSuccessStatusCode();
    }

    private static Task<HttpResponseMessage> OrdinaryAsync(HttpClient client, string form, string writer)
    {
        var metadata = new { name = "Stale", isEnabled = true };
        var definition = new { jsonData = """{"title":"Stale definition"}""", isDraft = false };
        return writer switch
        {
            "patch-form" => client.PatchAsJsonAsync(form, metadata, Cancellation),
            "put-form" => client.PutAsJsonAsync(form, metadata, Cancellation),
            "put-active" => client.PutAsJsonAsync(form + "/definition", definition, Cancellation),
            "patch-active" => client.PatchAsJsonAsync(form + "/definition", definition, Cancellation),
            "create-definition" => client.PostAsJsonAsync(form + "/definitions", definition, Cancellation),
            "delete-form" => client.DeleteAsync(form, Cancellation),
            _ => throw new ArgumentOutOfRangeException(nameof(writer))
        };
    }

    [Theory]
    [InlineData("folders")]
    [InlineData("themes")]
    public async Task A_related_deletion_losing_a_form_revision_rolls_back_all_its_changes(string collection)
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(admin);
        var name = $"race-{Guid.NewGuid():N}";
        using var created = await admin.PostAsJsonAsync("/api/" + collection, new { name, slug = name, jsonData = "{}" }, Cancellation);
        created.EnsureSuccessStatusCode();
        var resource = await created.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        var id = resource.GetProperty("id").GetString()!;
        var field = collection == "themes" ? "themeId" : "folderId";
        using var assigned = await admin.PatchAsJsonAsync(form, new Dictionary<string, string> { [field] = id }, Cancellation);
        assigned.EnsureSuccessStatusCode();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(publisher, form, EDITED);

        // Act
        var gate = fixture.Factory.Services.GetRequiredService<AppCommandGate>();
        using var pause = gate.PauseAt(OrdinaryWrite());
        var deleting = admin.DeleteAsync($"/api/{collection}/{id}", Cancellation);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        using var start = await StartAsync(publisher, form);
        var outcome = await PollAsync(publisher, start.Headers.Location!);
        pause.Release();
        using var conflict = await deleting;

        // Assert
        await AssertRevisionConflictAsync(conflict);
        await VerifyFrozenCommitAsync(host.Services, outcome, revision: 3);
        var current = await admin.GetFromJsonAsync<JsonElement>(form, Cancellation);
        Assert.Equal(id, current.GetProperty(field).GetString());
        var readPath = collection == "folders" ? $"/api/folders/by-slug/{name}" : $"/api/themes/{id}";
        using var stillExists = await admin.GetAsync(readPath, Cancellation);
        stillExists.EnsureSuccessStatusCode();
    }

    private static async Task AssertRevisionConflictAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal("form_revision_conflict", problem.GetProperty("errorCode").GetString());
        Assert.Contains("Reload", problem.GetProperty("detail").GetString());
    }

    private static async Task AssertRolledBackAsync(IServiceProvider services, string path)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var formId = FormId(path);
        var definitions = await db.FormDefinitions.Where(d => d.FormId == formId).ToListAsync(Cancellation);
        Assert.Equal(2, definitions.Count);
        Assert.All(definitions, d => Assert.DoesNotContain("Stale", d.JsonData));
        Assert.DoesNotContain("Stale", (await db.Forms.SingleAsync(f => f.Id == formId, Cancellation)).Name);
        Assert.False(await db.OutboxMessages.AnyAsync(m => m.EventType == "form.updated", Cancellation));
    }

    [GeneratedRegex("""(?:UPDATE\s+["\[]Form(?:s|Definitions)["\]]|INSERT\s+INTO\s+["\[]FormDefinitions["\]])""", RegexOptions.IgnoreCase)]
    private static partial Regex OrdinaryWrite();

}
