using System.Net.Http.Json;
using System.Text.Json;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task A_legacy_definition_write_moves_the_live_number_in_both_form_reads_and_the_draft()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await SaveVersionAsync(editor, form, EDITED);

        // POST /forms stores a draft definition, which loses its ordinal once replaced; published legacy definitions keep theirs.
        foreach (var json in new[] { PUBLISHED, EDITED })
        {
            using var created = await editor.PostAsJsonAsync($"{form}/definitions", new { isDraft = false, jsonData = json }, Cancellation);
            created.EnsureSuccessStatusCode();
        }

        await AssertMixedWriterNumberAsync(editor, form, 2);
        var detail = await editor.GetFromJsonAsync<JsonElement>(form, Cancellation);
        Assert.False(detail.GetProperty("hasUnpublishedChanges").GetBoolean());
        var draft = await editor.GetFromJsonAsync<JsonElement>($"{form}/draft", Cancellation);
        Assert.Equal(2, draft.GetProperty("activeNumber").GetInt32());
        Assert.False(draft.GetProperty("hasUnpublishedChanges").GetBoolean());
    }
}
