using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Endatix.Core.Events;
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
    [InlineData("content")]
    [InlineData("pointer")]
    public async Task An_equal_publication_keeps_the_live_id_when_a_competing_legacy_write_is_refused(string change)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var original = await editor.GetFromJsonAsync<JsonElement>(form + "/definition", Cancellation);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableLegacyPublishing(b);
            b.UseSetting("Endatix:FeatureFlags:JobsModule", "true");
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(client, form);
        using var accepted = await StartAsync(client, form);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

        var changed = new { isDraft = false, jsonData = EDITED };
        using var denied = change == "content"
            ? await client.PutAsJsonAsync($"{form}/definitions/{original.GetProperty("id").GetString()}", changed, Cancellation)
            : await client.PostAsJsonAsync($"{form}/definitions", changed, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        var error = await denied.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal(change == "content" ? "definition_published" : "publication_in_progress", error.GetProperty("errorCode").GetString());
        var jobs = BackgroundWork.Of(host.Services);
        await jobs.StartJobsAsync(Cancellation);
        try
        {
            var result = await PollAsync(client, accepted.Headers.Location!);
            Assert.Equal("unchanged", result.GetProperty("outcome").GetString());
            Assert.Equal(original.GetProperty("id").GetString(), result.GetProperty("definitionId").GetString());
        }
        finally
        {
            await jobs.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_equal_legacy_draft_stays_unchanged_only_after_mandatory_checks_finish(bool incomplete)
    {
        // Arrange
        using var editor = await EditorAsync();
        var json = incomplete ? JsonSerializer.Serialize(new
        {
            elements = new[] { new { type = "matrix", name = "m", rows = Enumerable.Range(0, 2501).Select(i => $"r{i}") } }
        }) : PUBLISHED;
        var form = await CreateFormAsync(editor, json);
        var original = await editor.GetFromJsonAsync<JsonElement>(form + "/definition", Cancellation);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(client, form);

        // Act
        using var accepted = await StartAsync(client, form);
        var result = await PollAsync(client, accepted.Headers.Location!);

        // Assert
        if (incomplete)
        {
            Assert.Equal("refused", result.GetProperty("status").GetString());
            Assert.Contains(result.GetProperty("findings").GetProperty("findings").EnumerateArray(),
                f => f.GetProperty("code").GetString() == "column/check-incomplete" && f.GetProperty("blocking").GetBoolean());
        }
        else
        {
            Assert.Equal("unchanged", result.GetProperty("outcome").GetString());
            Assert.Equal(original.GetProperty("id").GetString(), result.GetProperty("definitionId").GetString());
            Assert.Equal(1, result.GetProperty("definitionNumber").GetInt32());
        }
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, (await db.Forms.FindAsync([FormId(form)], Cancellation))!.Revision);
        Assert.Equal(1, await db.FormDefinitions.CountAsync(d => d.FormId == FormId(form), Cancellation));
        Assert.False(await db.OutboxMessages.AnyAsync(m => m.EventType == FormDefinitionUpdatedEvent.EventTypeName, Cancellation));
        Assert.False(await db.FormDrafts.AnyAsync(d => d.FormId == FormId(form), Cancellation));
    }

    [Fact]
    public async Task A_historical_definition_remains_numbered_when_an_addressed_write_races_publication()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var first = await editor.GetFromJsonAsync<JsonElement>(form + "/definition", Cancellation);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableLegacyPublishing);
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        using var next = await publisher.PostAsJsonAsync(form + "/definitions", new { isDraft = false, jsonData = """{"title":"Second"}""" }, Cancellation);
        next.EnsureSuccessStatusCode();
        await RefreshDraftTagAsync(publisher, form);
        await SaveVersionAsync(publisher, form, EDITED);
        using var pause = host.Services.GetRequiredService<AppCommandGate>().PauseAt(LiveRowLock());
        using var accepted = await StartAsync(publisher, form);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(20), Cancellation);

        using var history = await editor.PatchAsJsonAsync($"{form}/definitions/{first.GetProperty("id").GetString()}",
            new { isDraft = false }, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, history.StatusCode);
        pause.Release();
        var result = await PollAsync(publisher, accepted.Headers.Location!);

        Assert.Equal("published", result.GetProperty("outcome").GetString());
        Assert.Equal(3, result.GetProperty("definitionNumber").GetInt32());
    }

    [Fact]
    public async Task Mixed_writers_assign_each_eligible_definition_one_ordinal_without_changing_existing_bindings()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var original = await editor.GetFromJsonAsync<JsonElement>(form + "/definition", Cancellation);
        var id = original.GetProperty("id").GetString();
        using var marked = await editor.PatchAsJsonAsync($"{form}/definitions/{id}", new { isDraft = false }, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, marked.StatusCode);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableLegacyPublishing);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        var two = await RunCheckedPublicationAsync(client, form, (host.Services, false));
        using var legacy = await client.PostAsJsonAsync(form + "/definitions", new { isDraft = false, jsonData = PUBLISHED }, Cancellation);
        legacy.EnsureSuccessStatusCode();
        var diff = await editor.GetFromJsonAsync<JsonElement>(form + DIFF, Cancellation);
        Assert.Equal(3, diff.GetProperty("publishedNumber").GetInt32());
        await AssertMixedWriterNumberAsync(editor, form, 3);
        var c = (await legacy.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("id").GetString()!;
        await StartPartialAsync(editor, form);
        await RefreshDraftTagAsync(client, form);
        await SaveVersionAsync(client, form, PUBLISHED);
        var three = await RunCheckedPublicationAsync(client, form, (host.Services, false));
        Assert.Equal("unchanged", three.GetProperty("outcome").GetString());
        Assert.Equal(3, three.GetProperty("definitionNumber").GetInt32());
        using var noLongerHistory = await editor.PatchAsJsonAsync($"{form}/definitions/{id}", new { isDraft = true }, Cancellation);
        Assert.Equal(HttpStatusCode.Conflict, noLongerHistory.StatusCode);
        await AssertMixedWriterNumberAsync(editor, form, 3);
        await SaveVersionAsync(client, form, EDITED);
        var four = await RunCheckedPublicationAsync(client, form, (host.Services, false));
        Assert.Equal(4, four.GetProperty("definitionNumber").GetInt32());
        await AssertMixedWriterNumberAsync(editor, form, 4);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var versionId = long.Parse(two.GetProperty("definitionId").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(2, (await db.FormDefinitions.FindAsync([versionId], Cancellation))!.Number);
        await VerifyPartialAsync(editor, form, c);
    }

    private static async Task RefreshDraftTagAsync(HttpClient client, string form)
    {
        using var current = await client.GetAsync(form + "/draft", Cancellation);
        current.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.IfMatch.Clear();
        client.DefaultRequestHeaders.IfMatch.Add(current.Headers.ETag!);
    }

    [Fact]
    public async Task Publication_numbers_do_not_count_the_same_legacy_row_again()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;

        // Act
        await SaveVersionAsync(client, form, EDITED);
        using var first = await StartAsync(client, form);
        var secondVersion = await PollAsync(client, first.Headers.Location!);
        await SaveVersionAsync(client, form, """{"title":"Third"}""");
        using var second = await StartAsync(client, form);
        var thirdVersion = await PollAsync(client, second.Headers.Location!);

        // Assert
        Assert.Equal(2, secondVersion.GetProperty("definitionNumber").GetInt32());
        Assert.Equal(3, thirdVersion.GetProperty("definitionNumber").GetInt32());
        Assert.NotEqual(secondVersion.GetProperty("definitionId").GetString(), thirdVersion.GetProperty("definitionId").GetString());
    }

    [Fact]
    public async Task A_publisher_cannot_poll_another_form_or_another_tenants_operation()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var first = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var second = await world.AsAsync(TestPersona.Creator, tenantIndex: 1, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(first);
        var otherForm = await CreateFormAsync(first);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = first.DefaultRequestHeaders.Authorization;
        await ObserveBaselineAsync(publisher, form);

        // Act
        using var started = await StartAsync(publisher, form);
        var item = await started.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        using var wrongForm = await publisher.GetAsync($"{otherForm}/publications/{item.GetProperty("id").GetString()}", Cancellation);
        using var otherPublisher = host.CreateClient();
        otherPublisher.DefaultRequestHeaders.Authorization = second.DefaultRequestHeaders.Authorization;
        using var wrongTenant = await otherPublisher.GetAsync(started.Headers.Location!, Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, wrongForm.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, wrongTenant.StatusCode);
    }

    [GeneratedRegex("""SELECT (?:Id FROM Forms WITH \((?:UPDLOCK|XLOCK, FORCESEEK)|"Id" FROM "Forms"[^\n]+FOR UPDATE)""")]
    private static partial Regex LiveRowLock();
}
