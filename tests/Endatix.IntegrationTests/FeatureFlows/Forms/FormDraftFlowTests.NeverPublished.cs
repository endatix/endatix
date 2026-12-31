using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ardalis.Specification.EntityFrameworkCore;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Specifications;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    private const string LIVE_BY_ID = "definitions/{live}";

    [Fact]
    public async Task A_new_form_has_no_publish_date_until_it_is_published()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);

        // Act and assert
        await AssertPublishedAsync(editor, form, published: false);
        await SaveVersionAsync(client, form, EDITED);
        await AssertPublishedAsync(editor, form, published: false);
        using var accepted = await StartAsync(client, form);
        await FinishAsync((host.Services, false), client, accepted.Headers.Location!);
        await AssertPublishedAsync(editor, form, published: true);
    }

    [Fact]
    public async Task A_form_a_server_path_creates_without_saying_it_is_published_takes_no_responses()
    {
        // Arrange
        using var editor = await EditorAsync();
        var existing = await CreateFormAsync(editor);
        using var scope = fixture.Factory.Services.CreateScope();
        var tenantId = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Forms.IgnoreQueryFilters()
            .Where(f => f.Id == IdOf(existing)).Select(f => f.TenantId).SingleAsync(Cancellation);

        // Act
        var created = await scope.ServiceProvider.GetRequiredService<IFormsRepository>().CreateFormWithDefinitionAsync(
            Form.Create(new FormCreateArgs(tenantId, $"server-{Guid.NewGuid():N}", IsEnabled: true)),
            new FormDefinition(tenantId, jsonData: PUBLISHED), Cancellation);

        // Assert
        var form = $"/api/forms/{created.Id}";
        await AssertPublishedAsync(editor, form, published: false);
        using var refused = await editor.PostAsJsonAsync($"{form}/submissions", new { isComplete = true, jsonData = "{}" }, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
    }

    [Theory]
    [InlineData("PATCH", "definition", false)]
    [InlineData("PATCH", "definition", true)]
    [InlineData("PUT", "definition", false)]
    [InlineData("PATCH", LIVE_BY_ID, false)]
    [InlineData("PUT", LIVE_BY_ID, false)]
    [InlineData("POST", "definitions", false)]
    [InlineData("POST", "definitions", true)]
    public async Task A_draft_edit_through_the_api_leaves_the_form_never_published(string method, string route, bool hasResponse)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        if (hasResponse)
        {
            await AddEarlierResponseAsync(editor, form);
        }

        // Act
        await SendAsync(editor, DefinitionWrite(method, await PathAsync(editor, form, route), isDraft: true));

        // Assert
        await AssertPublishedAsync(editor, form, published: false);
    }

    /// <summary>An edit that does not say whether it is a draft never publishes a new form, and the next read returns it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_edit_without_a_draft_flag_leaves_the_form_never_published(bool hasResponse)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        if (hasResponse)
        {
            await AddEarlierResponseAsync(editor, form);
        }

        // Act
        await SendAsync(editor, new(HttpMethod.Patch, $"{form}/definition") { Content = JsonContent.Create(new { jsonData = EDITED }) });

        // Assert
        await AssertPublishedAsync(editor, form, published: false);
        var draft = await editor.GetFromJsonAsync<JsonElement>($"{form}/draft", Cancellation);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(EDITED), JsonNode.Parse(draft.GetProperty("jsonData").GetString()!)), "the edit is read back");
    }

    [Theory]
    [InlineData("PATCH", "definition", false)]
    [InlineData("PATCH", "definition", true)]
    [InlineData("PUT", "definition", false)]
    [InlineData("PATCH", LIVE_BY_ID, false)]
    [InlineData("PUT", LIVE_BY_ID, false)]
    [InlineData("POST", "definitions", false)]
    public async Task A_form_published_through_the_api_stays_published(string method, string route, bool hasResponse)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        if (hasResponse)
        {
            await AddEarlierResponseAsync(editor, form);
        }

        await AssertPublishedAsync(editor, form, published: false);

        // Act
        await SendAsync(editor, DefinitionWrite(method, await PathAsync(editor, form, route), isDraft: false));

        // Assert: these routes date the publish by the live version, which an edit in place keeps.
        var read = await AssertPublishedAsync(editor, form, published: true);
        var live = await editor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        Assert.Equal(live.GetProperty("createdAt").GetDateTime().Ticks, PublishedAt(read).Ticks);

        // Neither an edit in place nor a new draft makes it a new form again.
        await SendAsync(editor, DefinitionWrite("PATCH", $"{form}/definition", isDraft: true));
        await AssertPublishedAsync(editor, form, published: true);
        await SendAsync(editor, DefinitionWrite("POST", $"{form}/definitions", isDraft: true));
        await AssertPublishedAsync(editor, form, published: true);
    }

    /// <summary>A sample stays one until a person changes it and that version is live, whichever way they do it.</summary>
    [Theory]
    [InlineData("nothing", true)]
    [InlineData("draft flag only", true)]
    [InlineData("in place", false)]
    [InlineData("in place, by id", false)]
    [InlineData("with a response", false)]
    [InlineData("new version", false)]
    public async Task Sample_forms_count_as_published_and_are_marked_until_changed(string change, bool isSample)
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var form = await SeedSampleAsync(scope.ServiceProvider, world.Tenants[0].Id, hasResponses: change == "with a response");

        // Act
        await (change switch
        {
            "nothing" => Task.CompletedTask,
            "draft flag only" => SendAsync(editor, new(HttpMethod.Patch, $"{form}/definition") { Content = JsonContent.Create(new { isDraft = false }) }),
            "in place, by id" => SendAsync(editor, DefinitionWrite("PATCH", await PathAsync(editor, form, LIVE_BY_ID), isDraft: false)),
            "new version" => SendAsync(editor, DefinitionWrite("POST", $"{form}/definitions", isDraft: false)),
            _ => SendAsync(editor, DefinitionWrite("PATCH", $"{form}/definition", isDraft: false)),
        });

        // Assert
        await AssertPublishedAsync(editor, form, published: true);
        var live = await db.Forms.IgnoreQueryFilters().Where(row => row.Id == IdOf(form)).Select(row => row.ActiveDefinitionId).SingleAsync(Cancellation);
        var samples = db.FormDefinitions.IgnoreQueryFilters().WithSpecification(new SampleVersionSpec());
        Assert.Equal(isSample, await samples.AnyAsync(version => version.Id == live, Cancellation));
    }

    /// <summary>Runs the sample data seeder; returns one of its forms, moved with the others to the editor's organization.</summary>
    private static async Task<string> SeedSampleAsync(IServiceProvider services, long tenantId, bool hasResponses)
    {
        var db = services.GetRequiredService<AppDbContext>();
        db.Add(new Tenant("Sample data", "sample01") { Id = AuthConstants.DEFAULT_ADMIN_TENANT_ID });
        await db.SaveChangesAsync(Cancellation);
        await services.GetRequiredService<DataSeeder>().SeedSampleDataAsync(db, Cancellation);

        var seeded = await db.FormDefinitions.IgnoreQueryFilters().AsNoTracking().ToListAsync(Cancellation);
        Assert.NotEmpty(seeded);
        Assert.All(seeded, definition => Assert.Equal("sample", definition.Source));
        // The seeder writes to organization 1: move the forms to the editor's, where the API can read them.
        await db.FormDefinitions.IgnoreQueryFilters().ExecuteUpdateAsync(set => set.SetProperty(row => row.TenantId, tenantId), Cancellation);
        await db.Forms.IgnoreQueryFilters().ExecuteUpdateAsync(set => set.SetProperty(row => row.TenantId, tenantId), Cancellation);
        await db.Submissions.IgnoreQueryFilters().ExecuteUpdateAsync(set => set.SetProperty(row => row.TenantId, tenantId), Cancellation);
        var answered = await db.Submissions.IgnoreQueryFilters().Select(row => row.FormId).Distinct().ToListAsync(Cancellation);
        return $"/api/forms/{seeded.First(definition => answered.Contains(definition.FormId) == hasResponses).FormId}";
    }

    /// <summary>Forms from before the mark, with or without the draft flag, have the creation time of their live version.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_earlier_form_counts_as_published(bool isDraft)
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var earlier = Form.Create(new FormCreateArgs(world.Tenants[0].Id, "Earlier"));
        db.Add(earlier);
        await db.SaveChangesAsync(Cancellation);
        AddEarlierVersion(earlier, isDraft);
        await db.SaveChangesAsync(Cancellation);

        // Act and assert
        var read = await AssertPublishedAsync(editor, $"/api/forms/{earlier.Id}", published: true);
        var made = await db.FormDefinitions.Where(row => row.FormId == earlier.Id).Select(row => row.CreatedAt).SingleAsync(Cancellation);
        Assert.Equal(DateTime.SpecifyKind(made, DateTimeKind.Utc), PublishedAt(read));
    }

    [Fact]
    public async Task The_publish_date_moves_with_each_publish_and_stays_when_the_form_is_turned_off()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);
        var before = DateTime.UtcNow;

        // Act
        await PublishAsync(EDITED);
        var first = await AssertPublishedAsync(editor, form, published: true);
        await PublishAsync("""{"title":"Second"}""");
        var second = await AssertPublishedAsync(editor, form, published: true);
        using var turnedOff = await editor.PatchAsJsonAsync(form, new { isEnabled = false }, Cancellation);
        turnedOff.EnsureSuccessStatusCode();
        var off = await AssertPublishedAsync(editor, form, published: true);

        // Assert
        Assert.InRange(PublishedAt(first), before.AddSeconds(-1), DateTime.UtcNow);
        Assert.Equal(DateTimeKind.Utc, PublishedAt(first).Kind);
        Assert.Equal(world.Tenants[0].Creator.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), first.GetProperty("publishedBy").GetString());
        Assert.True(PublishedAt(second) > PublishedAt(first));
        Assert.False(off.GetProperty("isEnabled").GetBoolean());
        Assert.Equal(PublishedAt(second), PublishedAt(off));
        Assert.Equal(second.GetProperty("publishedBy").GetString(), off.GetProperty("publishedBy").GetString());

        async Task PublishAsync(string json)
        {
            await SaveVersionAsync(client, form, json);
            using var accepted = await StartAsync(client, form);
            var ended = await FinishAsync((host.Services, false), client, accepted.Headers.Location!);
            Assert.Equal("published", ended.GetProperty("outcome").GetString());
        }
    }

    private static DateTime PublishedAt(JsonElement form) => form.GetProperty("publishedAt").GetDateTime();

    /// <summary>The form itself and its row in the list say the same: no date, no publisher and no version number before the first publish.</summary>
    private static async Task<JsonElement> AssertPublishedAsync(HttpClient editor, string form, bool published)
    {
        var detail = await editor.GetFromJsonAsync<JsonElement>(form, Cancellation);
        var page = await editor.GetFromJsonAsync<JsonElement>("/api/forms?pageSize=100", Cancellation);
        var row = Assert.Single(page.GetProperty("items").EnumerateArray(), item => item.GetProperty("id").GetString() == form.Split('/')[^1]);
        Assert.All(new[] { detail, row }, read =>
        {
            Assert.Equal(published ? JsonValueKind.String : JsonValueKind.Null, read.GetProperty("publishedAt").ValueKind);
            Assert.True(published || read.GetProperty("publishedBy").ValueKind == JsonValueKind.Null, "no publisher without a publish date");
            Assert.Equal(published, read.GetProperty("activeNumber").ValueKind != JsonValueKind.Null);
        });
        Assert.Equal(detail.GetProperty("publishedAt").GetRawText(), row.GetProperty("publishedAt").GetRawText());
        Assert.Equal(detail.GetProperty("publishedBy").GetRawText(), row.GetProperty("publishedBy").GetRawText());
        return detail;
    }

    private static long IdOf(string form) => long.Parse(form.Split('/')[^1]);

    /// <summary>The route on this form, with the live version's id where <see cref="LIVE_BY_ID"/> asks for it.</summary>
    private static async Task<string> PathAsync(HttpClient editor, string form, string route)
    {
        return $"{form}/{route.Replace("{live}", await OnlyVersionAsync(editor, form), StringComparison.Ordinal)}";
    }

    private static HttpRequestMessage DefinitionWrite(string method, string path, bool isDraft) => new(new HttpMethod(method), path)
    {
        Content = JsonContent.Create(new { isDraft, jsonData = $$"""{"title":"{{Guid.NewGuid():N}}"}""" }),
    };

    private static async Task SendAsync(HttpClient editor, HttpRequestMessage request)
    {
        using (request)
        {
            using var response = await editor.SendAsync(request, Cancellation);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Cancellation));
        }
    }

    /// <summary>A response from a release that took them before the first publish: the API refuses one now.</summary>
    private async Task AddEarlierResponseAsync(HttpClient editor, string form) =>
        await AddResponseAsync(fixture.Factory.Services, form, long.Parse(await OnlyVersionAsync(editor, form)));

    /// <summary>The id of the one version a new form has. Only staff can read it before the first publish.</summary>
    private static async Task<string> OnlyVersionAsync(HttpClient editor, string form)
    {
        var page = await editor.GetFromJsonAsync<JsonElement>($"{form}/definitions", Cancellation);
        return Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("id").GetString()!;
    }
}
