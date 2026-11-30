using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task Protected_discard_restores_the_observed_document_and_advances_the_draft()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor);
        await EditDraftAsync(editor, form);
        var token = await LiveTargetAsync(editor, form);
        await RevokeCreatorGrantAsync(world, "forms.publish");
        using var request = DiscardRequest(form, token);

        using var response = await editor.SendAsync(request, Cancellation);

        response.EnsureSuccessStatusCode();
        Assert.Equal("\"3\"", response.Headers.ETag!.Tag);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        Assert.Equal("Live", JsonSerializer.Deserialize<JsonElement>(body.GetProperty("jsonData").GetString()!).GetProperty("title").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Protected_discard_rejects_a_replaced_pointer_or_changed_legacy_document(bool replacePointer)
    {
        using var editor = await EditorAsync();
        var services = fixture.Factory.Services;
        var id = await PreviouslyPublishedForm.SeedUnnumberedAsync(services, editor, PUBLISHED);
        var form = $"/api/forms/{id}";
        await EditDraftAsync(editor, form);
        var token = await LiveTargetAsync(editor, form);
        if (replacePointer)
        {
            await PreviouslyPublishedForm.AppendHistoricalAsync(services, id, PUBLISHED);
        }
        else
        {
            await PreviouslyPublishedForm.EditHistoricalAsync(services, id, """{"title":"Changed"}""");
        }

        await AssertStaleDiscardAsync(editor, form, token);
    }

    [Theory]
    [InlineData("bad")]
    [InlineData("duplicate")]
    public async Task Protected_discard_refuses_malformed_live_target_headers(string kind)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await EditDraftAsync(editor, form);
        using var request = DiscardRequest(form, kind == "duplicate" ? new string('f', 64) : "bad");
        if (kind == "duplicate")
        {
            request.Headers.Add("If-Live-Target", new string('a', 64));
        }
        using var response = await editor.SendAsync(request, Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var current = await editor.GetAsync(form + "/draft", Cancellation);
        Assert.Equal("\"2\"", current.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task Protected_discard_refuses_a_real_intervening_publication_without_a_draft_advance()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var publisher = host.CreateClient();
        publisher.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(publisher, form, EDITED);
        var token = await LiveTargetAsync(editor, form);

        using var accepted = await StartAsync(publisher, form);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var publication = await PollAsync(publisher, accepted.Headers.Location!);
        Assert.Equal("published", publication.GetProperty("outcome").GetString());
        Assert.Equal(2, publication.GetProperty("definitionNumber").GetInt32());
        Assert.NotEqual(token, await LiveTargetAsync(editor, form));
        await AssertStaleDiscardAsync(editor, form, token);
    }

    [Fact]
    public async Task Protected_discard_refuses_a_present_but_empty_live_header()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await EditDraftAsync(editor, form);
        // TestHost's HttpClient adapter drops empty headers while copying them.
        var server = Assert.IsType<TestServer>(fixture.Factory.Services.GetRequiredService<IServer>());
        var context = await server.SendAsync(http =>
        {
            http.Request.Scheme = "https";
            http.Request.Method = "DELETE";
            http.Request.Path = form + "/draft";
            http.Request.Headers.Authorization = editor.DefaultRequestHeaders.Authorization!.ToString();
            http.Request.Headers.IfMatch = "\"2\"";
            http.Request.Headers["If-Live-Target"] = string.Empty;
        }, Cancellation);
        Assert.Equal(400, context.Response.StatusCode);
        using var current = await editor.GetAsync(form + "/draft", Cancellation);
        Assert.Equal("\"2\"", current.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task Protected_discard_of_a_projected_draft_preserves_the_existing_zero_precondition()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var diff = await editor.GetFromJsonAsync<JsonElement>(form + DIFF, Cancellation);
        editor.DefaultRequestHeaders.IfMatch.ParseAdd("\"0\"");
        editor.DefaultRequestHeaders.Add("If-Live-Target", diff.GetProperty("liveTargetToken").GetString());
        using var missing = await editor.DeleteAsync(form + "/draft", Cancellation);
        Assert.Equal(HttpStatusCode.PreconditionRequired, missing.StatusCode);
        editor.DefaultRequestHeaders.Add("If-Draft-Baseline", diff.GetProperty("baselineToken").GetString());
        using var discarded = await editor.DeleteAsync(form + "/draft", Cancellation);
        discarded.EnsureSuccessStatusCode();
        Assert.Equal("\"2\"", discarded.Headers.ETag!.Tag);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Protected_discard_holds_both_live_rows_until_the_history_write(bool pointer)
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await EditDraftAsync(editor, form);
        using var request = DiscardRequest(form, await LiveTargetAsync(editor, form));
        using var scope = fixture.Factory.Services.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await writer.Database.OpenConnectionAsync(Cancellation);
        var session = writer.Database.IsSqlServer() ? await SqlSessionAsync(writer) :
            await writer.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync(Cancellation);
        var gate = fixture.Factory.Services.GetRequiredService<AppCommandGate>();
        using var pause = gate.PauseAtCommitAfter(DraftOperationsWrite());
        var discard = editor.SendAsync(request, Cancellation);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        var edit = EditLegacyRowAsync(writer, FormId(form), pointer);
        try
        {
            await WaitForBlockedWriterAsync(fixture.Factory.Services, session);
        }
        finally
        {
            pause.Release();
            await Task.WhenAll(discard, edit);
        }
        using var response = await discard;
        response.EnsureSuccessStatusCode();
        Assert.Equal(1, await edit);
        Assert.Equal("\"3\"", response.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task Protected_discard_concedes_to_an_ordinary_edit_after_reading_the_draft()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await EditDraftAsync(editor, form);
        using var request = DiscardRequest(form, await LiveTargetAsync(editor, form));
        using var pause = fixture.Factory.Services.GetRequiredService<AppCommandGate>().PauseAt(DraftHeadUpdate());
        var discard = editor.SendAsync(request, Cancellation);
        await pause.Reached.WaitAsync(TimeSpan.FromSeconds(15), Cancellation);
        editor.DefaultRequestHeaders.IfMatch.ParseAdd("\"2\"");
        const string winner = """{"title":"Winner"}""";
        using var edit = await editor.PutAsJsonAsync(form + "/draft", new { jsonData = winner }, Cancellation);
        edit.EnsureSuccessStatusCode();
        pause.Release();

        using var refused = await discard;
        Assert.Equal(HttpStatusCode.PreconditionFailed, refused.StatusCode);
        Assert.Equal("\"3\"", refused.Headers.ETag!.Tag);
        var current = await editor.GetFromJsonAsync<JsonElement>(form + "/draft", Cancellation);
        Assert.Equal(winner, current.GetProperty("jsonData").GetString());
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(3, await db.FormDraftOperations.CountAsync(o => o.FormId == FormId(form), Cancellation));
    }

    [Fact]
    public async Task Protected_discard_refuses_an_intervening_live_document_too_deep_to_project()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await EditDraftAsync(editor, form);
        using var request = DiscardRequest(form, await LiveTargetAsync(editor, form));
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var unreadable = "{\"array\":" + new string('[', 70) + "1" + new string(']', 70) + "}";
        await db.FormDefinitions.Where(d => d.FormId == FormId(form))
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.JsonData, unreadable), Cancellation);

        using var refused = await editor.SendAsync(request, Cancellation);
        Assert.Equal(HttpStatusCode.PreconditionFailed, refused.StatusCode);
        Assert.Equal(2, await db.FormDraftOperations.CountAsync(o => o.FormId == FormId(form), Cancellation));
        Assert.Equal(EDITED, await db.FormDrafts.Where(d => d.FormId == FormId(form)).Select(d => d.JsonData).SingleAsync(Cancellation));
    }

    private async Task AssertStaleDiscardAsync(HttpClient editor, string form, string token)
    {
        using var request = DiscardRequest(form, token);
        using var response = await editor.SendAsync(request, Cancellation);

        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
        Assert.Equal("\"2\"", response.Headers.ETag!.Tag);
        var current = await editor.GetFromJsonAsync<JsonElement>($"{form}/draft", Cancellation);
        Assert.Equal(EDITED, current.GetProperty("jsonData").GetString());
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(2, await db.FormDraftOperations.CountAsync(row => row.FormId == FormId(form), Cancellation));
    }

    private static async Task<string> LiveTargetAsync(HttpClient client, string form)
    {
        var diff = await client.GetFromJsonAsync<JsonElement>(form + DIFF, Cancellation);
        Assert.True(diff.GetProperty("publishedNumber").GetInt32() > 0);
        return diff.GetProperty("liveTargetToken").GetString()!;
    }

    private static HttpRequestMessage DiscardRequest(string form, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, $"{form}/draft");
        request.Headers.IfMatch.ParseAdd("\"2\"");
        Assert.True(request.Headers.TryAddWithoutValidation("If-Live-Target", token));
        return request;
    }
}
