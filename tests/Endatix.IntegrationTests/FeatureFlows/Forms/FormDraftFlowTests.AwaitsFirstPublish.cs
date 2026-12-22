using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.IntegrationTests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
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
        await SendAsync(editor, DefinitionWrite(method, $"{form}/{route}", isDraft: true));

        // Assert
        await AssertAwaitsFirstPublishAsync(editor, form, expected: true);
    }

    [Theory]
    [InlineData("PATCH", "definition", false)]
    [InlineData("PATCH", "definition", true)]
    [InlineData("PUT", "definition", false)]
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
        await SendAsync(editor, DefinitionWrite(method, $"{form}/{route}", isDraft: false));

        // Assert: neither an edit in place nor a new draft makes it a new form again.
        await AssertAwaitsFirstPublishAsync(editor, form, expected: false);
        await SendAsync(editor, DefinitionWrite("PATCH", $"{form}/definition", isDraft: true));
        await AssertAwaitsFirstPublishAsync(editor, form, expected: false);
        await SendAsync(editor, DefinitionWrite("POST", $"{form}/definitions", isDraft: true));
        await AssertAwaitsFirstPublishAsync(editor, form, expected: false);
    }

    [Fact]
    public async Task Sample_forms_do_not_await_a_first_publish_and_are_marked()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        db.Add(new Tenant("Sample data", "sample01") { Id = AuthConstants.DEFAULT_ADMIN_TENANT_ID });
        await db.SaveChangesAsync(Cancellation);

        // Act
        await scope.ServiceProvider.GetRequiredService<DataSeeder>().SeedSampleDataAsync(db, Cancellation);

        // Assert
        var seeded = await db.FormDefinitions.IgnoreQueryFilters().AsNoTracking().ToListAsync(Cancellation);
        Assert.NotEmpty(seeded);
        Assert.All(seeded, definition => Assert.Equal("sample", definition.Source));
        // The seeder writes to organization 1: move the forms to the editor's, where the API can read them.
        var tenantId = world.Tenants[0].Id;
        await db.FormDefinitions.IgnoreQueryFilters().ExecuteUpdateAsync(set => set.SetProperty(row => row.TenantId, tenantId), Cancellation);
        await db.Forms.IgnoreQueryFilters().ExecuteUpdateAsync(set => set.SetProperty(row => row.TenantId, tenantId), Cancellation);
        await AssertAwaitsFirstPublishAsync(editor, $"/api/forms/{seeded[0].FormId}", expected: false);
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
