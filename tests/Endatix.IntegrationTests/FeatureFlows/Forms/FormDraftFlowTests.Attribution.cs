using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task A_saved_draft_names_the_author_who_saved_it()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor);

        // Act
        await SaveVersionAsync(editor, form, EDITED);
        var draft = await editor.GetFromJsonAsync<JsonElement>($"{form}/draft", Cancellation);

        // Assert
        var author = draft.GetProperty("lastModifiedBy");
        Assert.Equal("user", author.GetProperty("kind").GetString());
        Assert.Equal(world.Tenants[0].Creator.Id.ToString(CultureInfo.InvariantCulture), author.GetProperty("userId").ToString());
    }

    [Fact]
    public async Task A_live_survey_nested_past_the_parser_depth_still_has_a_draft_to_read_and_discard()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.FormDefinitions.Where(d => d.FormId == FormId(form))
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.JsonData, _deepLegacy), Cancellation);
        }

        // Act
        using var read = await editor.GetAsync($"{form}/draft", Cancellation);
        var draft = await read.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        await SaveVersionAsync(editor, form, EDITED);
        var token = (await editor.GetFromJsonAsync<JsonElement>($"{form}/draft", Cancellation)).GetProperty("liveTargetToken").GetString();
        using var discard = new HttpRequestMessage(HttpMethod.Delete, $"{form}/draft");
        discard.Headers.TryAddWithoutValidation("If-Live-Target", token);
        using var discarded = await editor.SendAsync(discard, Cancellation);

        // Assert
        read.EnsureSuccessStatusCode();
        Assert.Equal("0", draft.GetProperty("version").GetString());
        Assert.Equal(JsonValueKind.String, draft.GetProperty("liveTargetToken").ValueKind);
        discarded.EnsureSuccessStatusCode();
        var restored = await discarded.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.False(restored.GetProperty("hasUnpublishedChanges").GetBoolean());
        Assert.Equal(token, restored.GetProperty("liveTargetToken").GetString());
    }

    [Fact]
    public async Task Draft_writes_answer_with_the_live_target_token_of_the_draft_read()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var read = await editor.GetFromJsonAsync<JsonElement>($"{form}/draft", Cancellation);

        // Act
        await ObserveBaselineAsync(editor, form);
        using var put = await editor.PutAsJsonAsync($"{form}/draft", new { jsonData = EDITED }, Cancellation);
        put.EnsureSuccessStatusCode();
        editor.DefaultRequestHeaders.IfMatch.Clear();
        editor.DefaultRequestHeaders.IfMatch.Add(put.Headers.ETag!);
        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"{form}/draft");
        using var deleted = await editor.SendAsync(delete, Cancellation);
        deleted.EnsureSuccessStatusCode();

        // Assert
        var token = read.GetProperty("liveTargetToken").GetString();
        Assert.NotNull(token);
        Assert.Equal(token, (await put.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("liveTargetToken").GetString());
        Assert.Equal(token, (await deleted.Content.ReadFromJsonAsync<JsonElement>(Cancellation)).GetProperty("liveTargetToken").GetString());
    }

    private static readonly string _deepLegacy = """{"legacy":""" + new string('[', 70) + "0" + new string(']', 70) + "}";
}
