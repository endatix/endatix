using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    private static void EnableLegacyPublishing(IWebHostBuilder builder)
    {
        EnablePublication(builder, false);
        builder.UseSetting("Endatix:Forms:DefinitionDeprecationUtc", "2020-01-01T00:00:00Z");
    }

    [Theory]
    [InlineData("PUT", "definition", HttpStatusCode.OK)]
    [InlineData("PATCH", "definition", HttpStatusCode.OK)]
    [InlineData("POST", "definitions", HttpStatusCode.Created)]
    public async Task Legacy_writes_publish_inline_and_retries_keep_the_definition_id(string method, string path, HttpStatusCode status)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableLegacyPublishing);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var initial = await client.GetFromJsonAsync<JsonElement>($"{form}/definitions/by-number/1", Cancellation);
        var before = await PublicationRowsAsync(world.Services, form);

        Task<string> SaveAsync() => SaveLegacyAsync(client, $"{form}/{path}", (method, status));

        var id = await SaveAsync();
        var live = await client.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        live.GetProperty("id").GetString().Should().Be(id);
        var changed = await PublicationRowsAsync(world.Services, form);
        TestContext.Current.TestOutputHelper!.WriteLine($"(revision, events, definitions, draft version, operations) {before} -> {changed}");
        changed.Revision.Should().Be(before.Revision + 1);
        changed.Events.Should().Be(before.Events + 1);
        changed.Definitions.Should().Be(before.Definitions + 1);
        (await SaveAsync()).Should().Be(id);
        using var refused = await client.PutAsJsonAsync($"{form}/definition", new { isDraft = false, jsonData = CheckedSurvey("panel") }, Cancellation);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PublicationRowsAsync(world.Services, form)).Should().Be(changed);
        await AssertAddressedWritesRefusedAsync(client, form, initial.GetProperty("id").GetString()!);
    }

    private static async Task<string> SaveLegacyAsync(HttpClient client, string route, (string Method, HttpStatusCode Status) requestType)
    {
        using var request = new HttpRequestMessage(new HttpMethod(requestType.Method), route)
        { Content = JsonContent.Create(new { isDraft = false, jsonData = EDITED }) };
        using var response = await client.SendAsync(request, Cancellation);
        var body = await response.Content.ReadAsStringAsync(Cancellation);
        response.StatusCode.Should().Be(requestType.Status, body);
        response.Headers.GetValues("Deprecation").Should().Equal("@1577836800");
        TestContext.Current.TestOutputHelper!.WriteLine($"{requestType.Method} {route}: {(int)response.StatusCode} Deprecation: @1577836800 {body}");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("id").GetString()!;
    }

    private static async Task AssertAddressedWritesRefusedAsync(HttpClient client, string form, string id)
    {
        foreach (var verb in new[] { HttpMethod.Put, HttpMethod.Patch })
        {
            using var request = new HttpRequestMessage(verb, $"{form}/definitions/{id}")
            { Content = JsonContent.Create(new { isDraft = true, jsonData = "{}" }) };
            using var denied = await client.SendAsync(request, Cancellation);
            denied.StatusCode.Should().Be(HttpStatusCode.Conflict);
            var problem = await denied.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
            problem.GetProperty("errorCode").GetString().Should().Be("definition_published");
            TestContext.Current.TestOutputHelper!.WriteLine($"{verb} {request.RequestUri}: 409 {problem}");
        }
    }

    private static async Task<(long Revision, int Events, int Definitions, long Version, int Operations)> PublicationRowsAsync(IServiceProvider services, string route)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = long.Parse(route.Split('/')[^1]);
        var revision = await db.Forms.Where(f => f.Id == id).Select(f => f.Revision).SingleAsync(Cancellation);
        return (revision, await db.OutboxMessages.CountAsync(e => e.EventType == "form.definition.updated", Cancellation),
            await db.FormDefinitions.CountAsync(d => d.FormId == id, Cancellation),
            await db.FormDrafts.Where(d => d.FormId == id).Select(d => d.Version).SingleOrDefaultAsync(Cancellation),
            await db.FormDraftOperations.CountAsync(d => d.FormId == id, Cancellation));
    }

    [Fact]
    public async Task Legacy_writes_without_a_cutover_date_are_unavailable_before_any_write()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnablePublication(b, false);
            b.UseSetting("Endatix:Forms:DefinitionDeprecationUtc", "");
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var before = await PublicationRowsAsync(host.Services, form);
        var body = new { isDraft = false, jsonData = EDITED };
        using var put = await client.PutAsJsonAsync($"{form}/definition", body, Cancellation);
        using var patch = await client.PatchAsJsonAsync($"{form}/definition", body, Cancellation);
        using var post = await client.PostAsJsonAsync($"{form}/definitions", body, Cancellation);
        new[] { put, patch, post }.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.ServiceUnavailable);
        (await PublicationRowsAsync(host.Services, form)).Should().Be(before);
    }

    [Fact]
    public async Task Legacy_status_only_patch_keeps_a_newer_unpublished_draft()
    {
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await SaveVersionAsync(editor, form, EDITED);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableLegacyPublishing);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var before = await PublicationRowsAsync(host.Services, form);

        using var patch = await client.PatchAsJsonAsync($"{form}/definition", new { isDraft = false }, Cancellation);

        patch.EnsureSuccessStatusCode();
        var published = await patch.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        published.GetProperty("jsonData").GetString().Should().Contain("Live");
        var draft = await client.GetFromJsonAsync<JsonElement>($"{form}/draft", Cancellation);
        draft.GetProperty("jsonData").GetString().Should().Be(EDITED);
        (await PublicationRowsAsync(host.Services, form)).Should().Be(before);
    }

    [Fact]
    public async Task Legacy_write_routes_refuse_an_edit_only_role()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor);
        await RevokeCreatorGrantAsync(world, "forms.publish");
        var body = new { isDraft = false, jsonData = EDITED };
        using var put = await editor.PutAsJsonAsync($"{form}/definition", body, Cancellation);
        using var patch = await editor.PatchAsJsonAsync($"{form}/definition", body, Cancellation);
        using var post = await editor.PostAsJsonAsync($"{form}/definitions", body, Cancellation);
        new[] { put, patch, post }.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Forbidden);
    }
}
