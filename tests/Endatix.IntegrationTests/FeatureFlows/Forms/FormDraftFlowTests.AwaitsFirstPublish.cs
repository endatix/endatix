using System.Net.Http.Json;
using System.Text.Json;
using Ardalis.Specification.EntityFrameworkCore;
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
    public async Task A_new_form_awaits_its_first_publish_until_it_is_published()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        await using var host = PublicationHost(jobs: false);
        using var client = ClientAs(host, editor);

        // Act and assert
        await AssertAwaitsFirstPublishAsync(editor, form, expected: true);
        await SaveVersionAsync(client, form, EDITED);
        await AssertAwaitsFirstPublishAsync(editor, form, expected: true);
        using var accepted = await StartAsync(client, form);
        await FinishAsync((host.Services, false), client, accepted.Headers.Location!);
        await AssertAwaitsFirstPublishAsync(editor, form, expected: false);
    }

    [Theory]
    [InlineData("PATCH", "definition", false)]
    [InlineData("PATCH", "definition", true)]
    [InlineData("PUT", "definition", false)]
    [InlineData("PATCH", LIVE_BY_ID, false)]
    [InlineData("PUT", LIVE_BY_ID, false)]
    [InlineData("POST", "definitions", false)]
    [InlineData("POST", "definitions", true)]
    public async Task A_draft_edit_through_the_api_keeps_the_form_waiting(string method, string route, bool hasResponse)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        if (hasResponse)
        {
            await AddResponseAsync(editor, form);
        }

        // Act
        await SendAsync(editor, DefinitionWrite(method, await PathAsync(editor, form, route), isDraft: true));

        // Assert
        await AssertAwaitsFirstPublishAsync(editor, form, expected: true);
    }

    [Theory]
    [InlineData("PATCH", "definition", false)]
    [InlineData("PATCH", "definition", true)]
    [InlineData("PUT", "definition", false)]
    [InlineData("PATCH", LIVE_BY_ID, false)]
    [InlineData("PUT", LIVE_BY_ID, false)]
    [InlineData("POST", "definitions", false)]
    public async Task A_form_published_through_the_api_never_waits_again(string method, string route, bool hasResponse)
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        if (hasResponse)
        {
            await AddResponseAsync(editor, form);
        }

        // Act
        await SendAsync(editor, DefinitionWrite(method, await PathAsync(editor, form, route), isDraft: false));

        // Assert: neither an edit in place nor a new draft makes it a new form again.
        await AssertAwaitsFirstPublishAsync(editor, form, expected: false);
        await SendAsync(editor, DefinitionWrite("PATCH", $"{form}/definition", isDraft: true));
        await AssertAwaitsFirstPublishAsync(editor, form, expected: false);
        await SendAsync(editor, DefinitionWrite("POST", $"{form}/definitions", isDraft: true));
        await AssertAwaitsFirstPublishAsync(editor, form, expected: false);
    }

    /// <summary>A sample stays one until a person changes it and that version is live, whichever way they do it.</summary>
    [Theory]
    [InlineData("nothing", true)]
    [InlineData("draft flag only", true)]
    [InlineData("in place", false)]
    [InlineData("in place, by id", false)]
    [InlineData("with a response", false)]
    [InlineData("new version", false)]
    public async Task Sample_forms_do_not_await_a_first_publish_and_are_marked_until_changed(string change, bool isSample)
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
        await AssertAwaitsFirstPublishAsync(editor, form, expected: false);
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

    /// <summary>Forms from before the field, with or without the draft flag.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_earlier_form_does_not_await_a_first_publish(bool isDraft)
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var earlier = Form.Create(new FormCreateArgs(world.Tenants[0].Id, "Earlier"));
        db.Add(earlier);
        await db.SaveChangesAsync(Cancellation);
        earlier.AddFormDefinition(new FormDefinition(world.Tenants[0].Id, isDraft));
        await db.SaveChangesAsync(Cancellation);

        // Act and assert
        await AssertAwaitsFirstPublishAsync(editor, $"/api/forms/{earlier.Id}", expected: false);
    }

    /// <summary>The form itself and its row in the list say the same.</summary>
    private static async Task AssertAwaitsFirstPublishAsync(HttpClient editor, string form, bool expected)
    {
        var detail = await editor.GetFromJsonAsync<JsonElement>(form, Cancellation);
        var page = await editor.GetFromJsonAsync<JsonElement>("/api/forms?pageSize=100", Cancellation);
        var row = Assert.Single(page.GetProperty("items").EnumerateArray(), item => item.GetProperty("id").GetString() == form.Split('/')[^1]);
        Assert.Equal(expected, detail.GetProperty("awaitsFirstPublish").GetBoolean());
        Assert.Equal(expected, row.GetProperty("awaitsFirstPublish").GetBoolean());
    }

    private static long IdOf(string form) => long.Parse(form.Split('/')[^1]);

    /// <summary>The route on this form, with the live version's id where <see cref="LIVE_BY_ID"/> asks for it.</summary>
    private static async Task<string> PathAsync(HttpClient editor, string form, string route)
    {
        var live = await editor.GetFromJsonAsync<JsonElement>($"{form}/definition", Cancellation);
        return $"{form}/{route.Replace("{live}", live.GetProperty("id").GetString(), StringComparison.Ordinal)}";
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

    private static async Task AddResponseAsync(HttpClient editor, string form)
    {
        using var response = await editor.PostAsJsonAsync($"{form}/submissions", new { isComplete = false, jsonData = "{}" }, Cancellation);
        response.EnsureSuccessStatusCode();
    }
}
