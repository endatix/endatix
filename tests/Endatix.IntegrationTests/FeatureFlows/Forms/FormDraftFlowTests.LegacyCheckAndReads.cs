using System.Net.Http.Json;
using System.Text.Json;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task A_legacy_definition_write_before_the_first_publication_still_shows_1_in_both_form_reads_and_the_draft()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await SaveVersionAsync(editor, form, EDITED);

        // No version has a stored number, so whichever is live shows 1.
        foreach (var json in new[] { PUBLISHED, EDITED })
        {
            using var created = await editor.PostAsJsonAsync($"{form}/definitions", new { isDraft = false, jsonData = json }, Cancellation);
            created.EnsureSuccessStatusCode();
        }

        await AssertMixedWriterNumberAsync(editor, form, 1);
        var detail = await editor.GetFromJsonAsync<JsonElement>(form, Cancellation);
        Assert.False(detail.GetProperty("hasUnpublishedChanges").GetBoolean());
        var draft = await editor.GetFromJsonAsync<JsonElement>($"{form}/draft", Cancellation);
        Assert.Equal(1, draft.GetProperty("activeNumber").GetInt32());
        Assert.False(draft.GetProperty("hasUnpublishedChanges").GetBoolean());
    }
}
