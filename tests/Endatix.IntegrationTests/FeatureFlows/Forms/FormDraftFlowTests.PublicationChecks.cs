using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task A_check_run_reuses_its_result_never_takes_the_slot_and_leaves_the_live_form()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await LiveFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        var token = await ObserveBaselineAsync(client, form);
        var earlier = (await DefinitionEventsAsync(host.Services, form)).Count;
        var latest = $"{form}/publications/latest-check";
        using var absent = await client.GetAsync(latest, Cancellation);

        // Act
        using var first = await StartCheckAsync(client, form);
        var checkedRun = await PollAsync(client, first.Headers.Location!);
        using var repeat = await StartCheckAsync(client, form);
        using var refresh = await StartCheckAsync(client, form, refresh: true);
        var read = await client.GetFromJsonAsync<JsonElement>(latest, Cancellation);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        Assert.Equal("checked", checkedRun.GetProperty("status").GetString());
        Assert.Equal("check", checkedRun.GetProperty("mode").GetString());
        Assert.Equal(token, checkedRun.GetProperty("baselineToken").GetString());
        Assert.Equal(JsonValueKind.Null, checkedRun.GetProperty("committedAt").ValueKind);
        Assert.Equal(first.Headers.Location, repeat.Headers.Location);
        Assert.NotEqual(first.Headers.Location, refresh.Headers.Location);
        Assert.EndsWith("/" + read.GetProperty("id").GetString(), refresh.Headers.Location!.OriginalString);
        await AssertLiveAsync(editor, form, PUBLISHED);
        Assert.Equal(earlier, (await DefinitionEventsAsync(host.Services, form)).Count);
        using var publish = await StartAsync(client, form);
        Assert.Equal(HttpStatusCode.Accepted, publish.StatusCode);
    }

    [Fact]
    public async Task The_latest_check_of_a_moved_draft_is_stale()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        await SaveVersionAsync(client, form, EDITED);
        using var started = await StartCheckAsync(client, form);
        var run = await PollAsync(client, started.Headers.Location!);
        var latest = $"{form}/publications/latest-check";
        var current = await client.GetFromJsonAsync<JsonElement>(latest, Cancellation);

        // Act
        using var moved = await client.PutAsJsonAsync($"{form}/draft", new { jsonData = WARNED }, Cancellation);
        moved.EnsureSuccessStatusCode();
        using var stale = await client.GetAsync(latest, Cancellation);
        client.DefaultRequestHeaders.IfMatch.Clear();
        client.DefaultRequestHeaders.IfMatch.Add(moved.Headers.ETag!);
        using var none = await client.GetAsync(latest, Cancellation);

        // Assert
        Assert.Equal(run.GetProperty("id").GetString(), current.GetProperty("id").GetString());
        Assert.Equal("checked", current.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal("\"3\"", stale.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
    }
}
