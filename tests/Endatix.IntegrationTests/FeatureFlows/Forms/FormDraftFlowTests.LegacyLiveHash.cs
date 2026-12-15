using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    private const string LIVE = """{"title":"Live","pages":[{"name":"p1","elements":[{"type":"text","name":"q1"}]}]}""";
    private const string PATCHED = """{"title":"Patched","pages":[{"name":"p1","elements":[{"type":"text","name":"q1"}]}]}""";
    private const string DRAFTED = """{"title":"Drafted","pages":[{"name":"p1","elements":[{"type":"text","name":"q1"}]}]}""";

    [Fact]
    public async Task A_legacy_form_compares_its_draft_with_the_live_json_it_was_created_or_patched_with()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor, LIVE);

        // Act / Assert: a form created through POST /forms has no unpublished changes.
        var created = await ReadDraftAsync(editor, form);
        SameJson(created.GetProperty("jsonData").GetString()!, LIVE).Should().BeTrue("PostgreSQL may store the live JSON with its keys reordered");
        created.GetProperty("hasUnpublishedChanges").GetBoolean().Should().BeFalse();
        var createdToken = created.GetProperty("baselineToken").GetString();

        // A legacy PATCH of the live definition shows in the version-zero read and moves its baseline.
        await PatchLiveAsync(editor, form, PATCHED);
        var patched = await ReadDraftAsync(editor, form);
        SameJson(patched.GetProperty("jsonData").GetString()!, PATCHED).Should().BeTrue();
        patched.GetProperty("hasUnpublishedChanges").GetBoolean().Should().BeFalse();
        patched.GetProperty("baselineToken").GetString().Should().NotBe(createdToken);
        using (var stale = await PutDraftAsync(editor, form, DRAFTED, createdToken!))
        {
            stale.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        }

        // A draft write against the patched live definition has unpublished changes, and the diff names the patched JSON.
        using (var saved = await PutDraftAsync(editor, form, DRAFTED, patched.GetProperty("baselineToken").GetString()!))
        {
            saved.StatusCode.Should().Be(HttpStatusCode.OK);
            saved.Headers.ETag!.Tag.Should().Be("\"2\"");
            (await saved.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("hasUnpublishedChanges").GetBoolean().Should().BeTrue();
        }
        var diff = await editor.GetFromJsonAsync<JsonElement>($"{form}/draft/diff?against=published", Cancellation);
        diff.GetProperty("publishedNumber").GetInt32().Should().Be(1);
        diff.GetProperty("publishedJson").GetString().Should().Contain("Patched");
        diff.GetProperty("changes").GetArrayLength().Should().BeGreaterThan(0);
        await AssertFormReadsAgreeAsync(editor, form, hasUnpublishedChanges: true);

        // A legacy PATCH that makes the live definition equal the draft clears the flag and empties the diff.
        await PatchLiveAsync(editor, form, DRAFTED);
        (await ReadDraftAsync(editor, form)).GetProperty("hasUnpublishedChanges").GetBoolean().Should().BeFalse();
        var equal = await editor.GetFromJsonAsync<JsonElement>($"{form}/draft/diff?against=published", Cancellation);
        equal.GetProperty("changes").GetArrayLength().Should().Be(0);
        await AssertFormReadsAgreeAsync(editor, form, hasUnpublishedChanges: false);
        await AssertNoPublicationFactsAsync(form);
    }

    private static bool SameJson(string left, string right) =>
        JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(left), JsonSerializer.Deserialize<JsonElement>(right));

    private static async Task<JsonElement> ReadDraftAsync(HttpClient client, string form)
    {
        using var read = await client.GetAsync($"{form}/draft", Cancellation);
        read.EnsureSuccessStatusCode();
        return await read.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
    }

    private static Task<HttpResponseMessage> PutDraftAsync(HttpClient client, string form, string json, string baseline)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"{form}/draft") { Content = JsonContent.Create(new { jsonData = json }) };
        request.Headers.TryAddWithoutValidation("If-Match", "\"0\"");
        request.Headers.TryAddWithoutValidation("If-Draft-Baseline", baseline);
        return client.SendAsync(request, Cancellation);
    }

    private static async Task AssertFormReadsAgreeAsync(HttpClient client, string form, bool hasUnpublishedChanges)
    {
        var detail = await client.GetFromJsonAsync<JsonElement>(form, Cancellation);
        detail.GetProperty("activeNumber").GetInt32().Should().Be(1);
        detail.GetProperty("hasUnpublishedChanges").GetBoolean().Should().Be(hasUnpublishedChanges);
        detail.GetProperty("publicationState").ValueKind.Should().Be(JsonValueKind.Null);
        var id = detail.GetProperty("id").GetString();
        var page = await client.GetFromJsonAsync<JsonElement>("/api/forms?pageSize=100", Cancellation);
        var item = page.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);
        item.GetProperty("activeNumber").GetInt32().Should().Be(1);
        item.GetProperty("hasUnpublishedChanges").GetBoolean().Should().Be(hasUnpublishedChanges);
        item.GetProperty("publicationState").ValueKind.Should().Be(JsonValueKind.Null);
    }

    private async Task AssertNoPublicationFactsAsync(string form)
    {
        var formId = FormId(form);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var definitions = await db.FormDefinitions.IgnoreQueryFilters().Where(d => d.FormId == formId).ToListAsync(Cancellation);
        definitions.Should().ContainSingle();
        definitions.Should().OnlyContain(d => d.Number == null && d.ContentHash == null && d.PublishedFromDraftVersion == null);
        foreach (var definition in definitions)
        {
            db.Entry(definition).Property<string?>("PublishedJson").CurrentValue.Should().BeNull();
        }
        (await db.FormPublications.IgnoreQueryFilters().AnyAsync(p => p.FormId == formId, Cancellation)).Should().BeFalse();
    }
}
