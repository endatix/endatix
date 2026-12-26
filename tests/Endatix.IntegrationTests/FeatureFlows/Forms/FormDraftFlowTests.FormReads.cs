using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.Forms.List;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Multitenancy;
using Endatix.IntegrationTests.Infrastructure;
using Endatix.IntegrationTests.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    private static async Task AssertMixedWriterNumberAsync(HttpClient editor, string path, int expected)
    {
        var live = await editor.GetFromJsonAsync<JsonElement>(path, Cancellation);
        var page = await editor.GetFromJsonAsync<JsonElement>("/api/forms?search=" + live.GetProperty("name").GetString(), Cancellation);
        Assert.Equal(expected, live.GetProperty("activeNumber").GetInt32());
        Assert.Equal(expected, Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("activeNumber").GetInt32());
    }

    [Fact]
    public async Task A_deleted_form_cannot_be_read_through_the_publication_projection()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var client = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var removed = await CreateFormAsync(client);
        var kept = await CreateFormAsync(client);
        using var deleted = await client.DeleteAsync(removed, Cancellation);
        deleted.EnsureSuccessStatusCode();

        // Act
        using var detail = await client.GetAsync(removed, Cancellation);

        // Assert
        Assert.Equal(System.Net.HttpStatusCode.NotFound, detail.StatusCode);
        var page = await client.GetFromJsonAsync<JsonElement>("/api/forms?search=draft-", Cancellation);
        Assert.Equal(1, page.GetProperty("totalRecords").GetInt32());
        Assert.Equal(kept.Split('/')[^1], Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task A_first_draft_has_no_publisher_or_live_number()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var empty = Form.Create(new FormCreateArgs(world.Tenants[0].Id, "First draft"));
        db.Add(empty);
        await db.SaveChangesAsync(Cancellation);
        var path = $"/api/forms/{empty.Id}";

        // Act
        var initial = await editor.GetFromJsonAsync<JsonElement>(path, Cancellation);

        // Assert
        Assert.False(initial.GetProperty("hasUnpublishedChanges").GetBoolean());
        await SaveVersionAsync(editor, path, EDITED);
        var page = await editor.GetFromJsonAsync<JsonElement>("/api/forms?search=First%20draft", Cancellation);
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.True(item.GetProperty("hasUnpublishedChanges").GetBoolean());
        foreach (var key in new[] { "activeNumber", "publishedAt", "publishedBy" })
        {
            Assert.Equal(JsonValueKind.Null, item.GetProperty(key).ValueKind);
            Assert.Equal(JsonValueKind.Null, initial.GetProperty(key).ValueKind);
        }
    }

    [Fact]
    public async Task One_form_and_twelve_forms_each_take_two_list_statements()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        List<string> created = [];
        for (var i = 0; i < 12; i++)
        {
            var path = await CreateFormAsync(editor);
            created.Add(path.Split('/')[^1]);
        }
        using var scope = world.Services.CreateScope();
        var services = scope.ServiceProvider;
        ((TenantContext)services.GetRequiredService<ITenantContext>()).SetTenant(world.Tenants[0].Id);

        // Act & Assert
        foreach (var size in new[] { 1, 12 })
        {
            using var counter = new StatementCounter([services.GetRequiredService<AppDbContext>()]);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = await services.GetRequiredService<IMediator>().Send(new ListFormsQuery(1, size, "draft-"), Cancellation);
            watch.Stop();
            Assert.True(result.IsSuccess);
            Assert.Equal(size, result.Value.Items.Count);
            Assert.Equal(12, result.Value.TotalRecords);
            Assert.Equal(created.AsEnumerable().Reverse().Take(size), result.Value.Items.Select(item => item.Id));
            Assert.All(result.Value.Items, form => Assert.Equal(1, form.ActiveNumber));
            TestContext.Current.TestOutputHelper!.WriteLine($"List of {size}: {counter.Count} statements in {watch.ElapsedMilliseconds} ms");
            Assert.Equal(2, counter.Count);
        }
    }

    [Fact]
    public async Task A_legacy_edit_outside_the_draft_depth_limit_still_allows_form_reads()
    {
        // Arrange
        using var editor = await EditorAsync();
        var path = await CreateFormAsync(editor);
        await SaveVersionAsync(editor, path, EDITED);
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var deep = """{"legacy":""" + new string('[', 70) + "0" + new string(']', 70) + "}";
        await db.FormDefinitions.Where(d => d.FormId == FormId(path)).ExecuteUpdateAsync(s => s.SetProperty(d => d.JsonData, deep), Cancellation);

        // Act & Assert
        await AssertFormReadsAsync(editor, path, true);
    }

    [Fact]
    public async Task Form_reads_compare_the_draft_to_the_live_definition()
    {
        // Arrange
        using var client = await EditorAsync();
        var path = await CreateFormAsync(client);
        await AssertFormReadsAsync(client, path, false);

        // Act
        await SaveVersionAsync(client, path, EDITED);

        // Assert
        await AssertFormReadsAsync(client, path, true);
        using var restored = await client.PutAsJsonAsync(path + "/draft", new { jsonData = """{"pages":[], "title":"Live"}""" }, Cancellation);
        restored.EnsureSuccessStatusCode();
        await AssertFormReadsAsync(client, path, false);
    }

    private static async Task AssertFormReadsAsync(HttpClient client, string path, bool pending, bool published = false)
    {
        var form = await client.GetFromJsonAsync<JsonElement>(path, Cancellation);
        var page = await client.GetFromJsonAsync<JsonElement>("/api/forms?search=" + form.GetProperty("name").GetString(), Cancellation);
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        foreach (var read in new[] { form, item })
        {
            Assert.Equal(1, read.GetProperty("activeNumber").GetInt32());
            Assert.Equal(published ? JsonValueKind.String : JsonValueKind.Null, read.GetProperty("publishedAt").ValueKind);
            Assert.Equal(JsonValueKind.Null, read.GetProperty("publishedBy").ValueKind);
            Assert.Equal(pending, read.GetProperty("hasUnpublishedChanges").GetBoolean());
        }
    }
}
