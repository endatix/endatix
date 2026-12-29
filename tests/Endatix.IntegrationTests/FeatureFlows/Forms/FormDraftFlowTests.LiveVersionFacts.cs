using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    private const string PUBLISHER_NAME = "Grace Hopper";

    [Fact]
    public async Task A_form_names_who_published_it_until_they_leave_the_organization()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await SignInAsync(world, TestPersona.TenantAdmin);
        using var publisher = await SignInAsync(world, TestPersona.Creator);
        await ChangeUserAsync(world, world.Tenants[0].Creator, user => user.DisplayName = PUBLISHER_NAME);
        var form = await CreateFormAsync(publisher);
        var unpublished = await admin.GetFromJsonAsync<JsonElement>(form, Cancellation);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, publisher);
        await SaveVersionAsync(client, form, EDITED);
        using var accepted = await StartAsync(client, form);
        await FinishAsync((host.Services, false), client, accepted.Headers.Location!);

        // Act
        var published = await admin.GetFromJsonAsync<JsonElement>(form, Cancellation);
        var row = await ListedAsync(admin, published);
        using var removed = await admin.DeleteAsync($"/api/users/{world.Tenants[0].Creator.Id}", Cancellation);
        removed.EnsureSuccessStatusCode();
        var afterLeaving = await admin.GetFromJsonAsync<JsonElement>(form, Cancellation);

        // Assert
        Assert.Null(PublisherName(unpublished));
        Assert.Equal(PUBLISHER_NAME, PublisherName(published));
        Assert.False(row.TryGetProperty("publishedByName", out _));
        Assert.Null(PublisherName(afterLeaving));
        Assert.Equal(published.GetProperty("publishedBy").GetString(), afterLeaving.GetProperty("publishedBy").GetString());
    }

    [Fact]
    public async Task A_form_says_when_its_draft_was_last_edited()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        var untouched = await DraftModifiedAtAsync(editor, form);
        using var saved = await FirstBatchAsync(editor, form);
        var head = await ReadHeadAsync(editor, form);

        // Act
        var edited = await DraftModifiedAtAsync(editor, form);
        await ScanAsync(DueAt(head).AddDays(3));
        var afterIdleSnapshot = await DraftModifiedAtAsync(editor, form);
        var snapshotHead = await ReadHeadAsync(editor, form);

        // Assert: the system's snapshot of an idle draft is not an edit.
        Assert.Null(untouched);
        Assert.Equal(head.GetProperty("lastModifiedAt").GetDateTime(), edited);
        Assert.NotEqual(head.GetProperty("version").GetString(), snapshotHead.GetProperty("version").GetString());
        Assert.Equal(edited, afterIdleSnapshot);

        editor.DefaultRequestHeaders.IfMatch.Clear();
        editor.DefaultRequestHeaders.IfMatch.Add(new($"\"{snapshotHead.GetProperty("version").GetString()}\""));
        await SaveVersionAsync(editor, form, PUBLISHED);
        var savedHead = await ReadHeadAsync(editor, form);
        Assert.Equal(savedHead.GetProperty("lastModifiedAt").GetDateTime(), await DraftModifiedAtAsync(editor, form));

        editor.DefaultRequestHeaders.IfMatch.Clear();
        editor.DefaultRequestHeaders.IfMatch.Add(new($"\"{savedHead.GetProperty("version").GetString()}\""));
        using var discarded = await editor.DeleteAsync($"{form}/draft", Cancellation);
        discarded.EnsureSuccessStatusCode();
        Assert.True(await DraftModifiedAtAsync(editor, form) > savedHead.GetProperty("lastModifiedAt").GetDateTime());
    }

    [Fact]
    public async Task The_forms_list_filters_by_whether_a_form_was_ever_published()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await SignInAsync(world, TestPersona.Creator);
        var live = await LiveFormAsync(editor);
        var closed = await LiveFormAsync(editor);
        await SwitchOffAsync(editor, closed);
        var edited = await CreateFormAsync(editor);
        await SaveVersionAsync(editor, edited, EDITED);
        editor.DefaultRequestHeaders.IfMatch.Clear();
        var switchedOff = await CreateFormAsync(editor);
        await SwitchOffAsync(editor, switchedOff);
        var (withoutVersion, legacyDraft) = await AddOlderFormsAsync(world);

        // Act & Assert
        await AssertListedAsync("isPublished=true", live, closed, legacyDraft);
        await AssertListedAsync("isPublished=false", edited, switchedOff, withoutVersion);
        await AssertListedAsync("isPublished=true&isEnabled=true", live, legacyDraft);
        await AssertListedAsync("isPublished=true&isEnabled=false", closed);
        await AssertListedAsync("isPublished=false&isEnabled=false", switchedOff);
        await AssertListedAsync("", live, closed, edited, switchedOff, withoutVersion, legacyDraft);

        async Task AssertListedAsync(string query, params string[] expected)
        {
            var all = await editor.GetFromJsonAsync<JsonElement>($"/api/forms?search=draft-&{query}", Cancellation);
            var second = await editor.GetFromJsonAsync<JsonElement>($"/api/forms?search=draft-&page=2&pageSize=1&{query}", Cancellation);
            var rows = all.GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(expected.Order(), rows.Select(row => $"/api/forms/{row.GetProperty("id").GetString()}").Order());
            Assert.Equal(expected.Length, second.GetProperty("totalRecords").GetInt32());
            Assert.Single(second.GetProperty("items").EnumerateArray());
            if (query.Contains("isPublished", StringComparison.Ordinal))
            {
                var published = query.Contains("isPublished=true", StringComparison.Ordinal);
                Assert.All(rows, row => Assert.Equal(published, row.GetProperty("publishedAt").ValueKind == JsonValueKind.String));
            }
        }
    }

    /// <summary>A form without any version, and one from before the never-published mark whose live version is flagged as a draft.</summary>
    private static async Task<(string WithoutVersion, string LegacyDraft)> AddOlderFormsAsync(IntegrationTestWorld world)
    {
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenantId = world.Tenants[0].Id;
        var withoutVersion = Form.Create(new FormCreateArgs(tenantId, "draft-without-a-version", IsEnabled: true));
        var legacyDraft = Form.Create(new FormCreateArgs(tenantId, "draft-legacy", IsEnabled: true));
        db.AddRange(withoutVersion, legacyDraft);
        await db.SaveChangesAsync(Cancellation);
        var definition = new FormDefinition(tenantId, isDraft: true, jsonData: PUBLISHED);
        legacyDraft.AddFormDefinition(definition);
        db.Add(definition);
        await db.SaveChangesAsync(Cancellation);
        return ($"/api/forms/{withoutVersion.Id}", $"/api/forms/{legacyDraft.Id}");
    }

    private static async Task SwitchOffAsync(HttpClient editor, string form)
    {
        using var response = await editor.PatchAsJsonAsync(form, new { isEnabled = false }, Cancellation);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<JsonElement> ListedAsync(HttpClient reader, JsonElement form)
    {
        var page = await reader.GetFromJsonAsync<JsonElement>("/api/forms?search=" + form.GetProperty("name").GetString(), Cancellation);
        return Assert.Single(page.GetProperty("items").EnumerateArray());
    }

    /// <summary>The draft's edit time, which the form and its row in the list agree on.</summary>
    private static async Task<DateTime?> DraftModifiedAtAsync(HttpClient reader, string form)
    {
        var detail = await reader.GetFromJsonAsync<JsonElement>(form, Cancellation);
        var row = await ListedAsync(reader, detail);
        var value = detail.GetProperty("draftModifiedAt");
        Assert.Equal(value.GetRawText(), row.GetProperty("draftModifiedAt").GetRawText());
        return value.Deserialize<DateTime?>();
    }

    private static string? PublisherName(JsonElement form) =>
        form.TryGetProperty("publishedByName", out var name) ? name.GetString() : null;
}
