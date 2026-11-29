using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Events;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData("ai", false)]
    [InlineData("template", true)]
    public async Task Creating_a_form_requires_create_only_and_a_claimed_source_never_publishes(string source, bool typed)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        using var creator = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        await RevokeCreatorGrantAsync(world, "forms.publish", "forms.edit");
        object body = typed
            ? new { name = "Imported template", isEnabled = true, formDefinitionSchema = new { title = "Typed" }, formDefinitionJsonData = "{}", source }
            : new { name = "Generated form", isEnabled = false, formDefinitionJsonData = """{"title":"Generated"}""", source };
        var created = await CreateDraftResponseAsync(creator, body);
        var id = long.Parse(created.GetProperty("id").GetString()!);
        Assert.Equal(JsonValueKind.Null, created.GetProperty("activeDefinitionId").ValueKind);
        Assert.Equal("1", created.GetProperty("draftVersion").GetString());

        creator.DefaultRequestHeaders.IfMatch.ParseAdd("\"1\"");
        using var denied = await StartAsync(creator, $"/api/forms/{id}");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var draft = await db.FormDrafts.SingleAsync(d => d.FormId == id, Cancellation);
        var seed = await db.FormDraftOperations.SingleAsync(d => d.FormId == id, Cancellation);
        Assert.Equal(draft.JsonData, seed.Payload);
        Assert.Equal(draft.ContentHash, seed.ContentHash);
        Assert.Equal((1L, "seed", world.Tenants[0].Creator.Id), (seed.Version, seed.Reason, seed.Actor.UserId!.Value));
        using var survey = JsonDocument.Parse(draft.JsonData);
        Assert.Equal(typed ? "Typed" : "Generated", survey.RootElement.GetProperty("title").GetString());
        Assert.False(await db.FormDefinitions.AnyAsync(d => d.FormId == id, Cancellation));
        Assert.False(await db.FormPublications.AnyAsync(d => d.FormId == id, Cancellation));
        Assert.False(await db.OutboxMessages.AnyAsync(e => e.EventType == FormDefinitionUpdatedEvent.EventTypeName, Cancellation));
        var message = await db.OutboxMessages.SingleAsync(e => e.EventType == "form.created", Cancellation);
        using var payload = JsonDocument.Parse(message.Payload);
        Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("activeDefinitionId").ValueKind);
        Assert.Equal("1", payload.RootElement.GetProperty("revision").GetString());
    }

    [Fact]
    public async Task Publish_permission_cannot_replace_create_permission()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        using var creator = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        await RevokeCreatorGrantAsync(world, "forms.create");
        using var denied = await creator.PostAsJsonAsync("/api/forms",
            new { name = "Denied", isEnabled = true, formDefinitionSchema = new { }, source = "template" }, Cancellation);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Forms.AnyAsync(f => f.Name == "Denied", Cancellation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task First_publication_retains_the_created_draft_until_its_findings_are_satisfied(bool blocking)
    {
        using var editor = await EditorAsync();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var json = blocking ? """{"elements":[{"type":"missingWidget","name":"q"}]}""" : """{"pages":[{"elements":[{"type":"text","name":"Id"}]}]}""";
        var created = await CreateDraftResponseAsync(client, new { name = "Imported", isEnabled = true, formDefinitionJsonData = json });
        var path = $"/api/forms/{created.GetProperty("id").GetString()}";
        client.DefaultRequestHeaders.IfMatch.ParseAdd($"\"{created.GetProperty("draftVersion").GetString()}\"");

        using var first = await StartAsync(client, path);
        var refused = await PollAsync(client, first.Headers.Location!);
        Assert.Equal("refused", refused.GetProperty("status").GetString());
        var findings = refused.GetProperty("findings");
        Assert.Equal(blocking ? "block" : "warn", findings.GetProperty("outcome").GetString());
        Assert.NotEmpty(findings.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("message").GetString()));
        var draft = await client.GetFromJsonAsync<JsonElement>(path + "/draft", Cancellation);
        Assert.Equal(json, draft.GetProperty("jsonData").GetString());
        using var live = await client.GetAsync(path + "/definition", Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, live.StatusCode);
        var keys = findings.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("key").GetString()).ToArray();
        using var retry = await client.PostAsJsonAsync(path + "/publications",
            new { partials = new { policy = "keep_all" }, acknowledgedFindings = keys }, Cancellation);
        var result = await PollAsync(client, retry.Headers.Location!);
        Assert.Equal(blocking ? "refused" : "completed", result.GetProperty("status").GetString());
        if (!blocking)
        {
            Assert.Equal(1, result.GetProperty("definitionNumber").GetInt32());
        }
    }

    [Fact]
    public async Task A_visible_draft_only_form_has_an_empty_submissions_page_but_cannot_take_responses()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var owner = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var other = await world.AsAsync(TestPersona.Creator, tenantIndex: 1, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var created = await CreateDraftResponseAsync(owner, new { name = "Not live", isEnabled = true, formDefinitionJsonData = "{}" });
        var path = $"/api/forms/{created.GetProperty("id").GetString()}/submissions";
        var page = await owner.GetFromJsonAsync<JsonElement>(path, Cancellation);
        Assert.Empty(page.GetProperty("items").EnumerateArray());
        Assert.Equal(0, page.GetProperty("totalRecords").GetInt32());
        using var foreign = await other.GetAsync(path, Cancellation);
        using var missing = await owner.GetAsync("/api/forms/1/submissions", Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var respondent = await owner.PostAsJsonAsync(path, new { isComplete = true, jsonData = "{}" }, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, respondent.StatusCode);
    }

    [Fact]
    public async Task The_create_response_cannot_publish_a_later_edit()
    {
        using var editor = await EditorAsync();
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        var created = await CreateDraftResponseAsync(client, new { name = "Generated", isEnabled = false, formDefinitionSchema = new { title = "First" } });
        var id = long.Parse(created.GetProperty("id").GetString()!);
        var form = $"/api/forms/{id}";
        client.DefaultRequestHeaders.IfMatch.ParseAdd($"\"{created.GetProperty("draftVersion").GetString()}\"");
        using var edited = await client.PutAsJsonAsync(form + "/draft", new { jsonData = EDITED }, Cancellation);
        edited.EnsureSuccessStatusCode();

        using var stale = await StartAsync(client, form);

        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(EDITED, await db.FormDrafts.Where(d => d.FormId == id).Select(d => d.JsonData).SingleAsync(Cancellation));
        Assert.False(await db.FormDefinitions.AnyAsync(d => d.FormId == id, Cancellation));
        Assert.False(await db.FormPublications.AnyAsync(p => p.FormId == id, Cancellation));
    }

    [Fact]
    public async Task Invalid_legacy_schema_rolls_back_the_entire_creation()
    {
        using var editor = await EditorAsync();
        using var invalid = await editor.PostAsJsonAsync("/api/forms",
            new { name = "Invalid schema", isEnabled = true, formDefinitionJsonData = """{"q":1,"q":2}""" }, Cancellation);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Forms.AnyAsync(f => f.Name == "Invalid schema", Cancellation));
        Assert.False(await db.FormDrafts.AnyAsync(Cancellation));
        Assert.False(await db.OutboxMessages.AnyAsync(e => e.EventType == "form.created", Cancellation));
    }

    private static async Task<JsonElement> CreateDraftResponseAsync(HttpClient client, object request)
    {
        using var response = await client.PostAsJsonAsync("/api/forms", request, Cancellation);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
    }
}
