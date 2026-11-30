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
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var client = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var removed = await CreateFormAsync(client);
        var kept = await CreateFormAsync(client);
        using var deleted = await client.DeleteAsync(removed, Cancellation);
        deleted.EnsureSuccessStatusCode();
        using var detail = await client.GetAsync(removed, Cancellation);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, detail.StatusCode);
        var page = await client.GetFromJsonAsync<JsonElement>("/api/forms?search=draft-", Cancellation);
        Assert.Equal(1, page.GetProperty("totalRecords").GetInt32());
        Assert.Equal(kept.Split('/')[^1], Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task An_unchanged_publication_keeps_the_time_and_actor_of_the_live_version()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = "Password123!" }, Cancellation);
        using var creator = await world.AsAsync(TestPersona.Creator, cancellationToken: Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: Cancellation);
        var path = await CreateFormAsync(creator);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(EnableInline);
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = creator.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, path, EDITED);
        using var publish = await StartAsync(client, path);
        Assert.Equal("published", (await PollAsync(client, publish.Headers.Location!)).GetProperty("outcome").GetString());
        var live = await client.GetFromJsonAsync<JsonElement>(path, Cancellation);
        Assert.Equal(2, live.GetProperty("activeNumber").GetInt32());
        Assert.False(live.GetProperty("hasUnpublishedChanges").GetBoolean());
        Assert.Equal(world.Tenants[0].Creator.Id.ToString(), live.GetProperty("publishedBy").GetString());
        Assert.False(live.TryGetProperty("$type", out _));

        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        using var repeat = await StartAsync(client, path);
        Assert.Equal("unchanged", (await PollAsync(client, repeat.Headers.Location!)).GetProperty("outcome").GetString());
        var page = await client.GetFromJsonAsync<JsonElement>("/api/forms?search=" + live.GetProperty("name").GetString(), Cancellation);
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.False(item.TryGetProperty("$type", out _));
        Assert.Equal(world.Tenants[0].Creator.Id.ToString(), item.GetProperty("publishedBy").GetString());
        foreach (var key in new[] { "activeNumber", "publishedAt", "publishedBy" })
        {
            Assert.Equal(live.GetProperty(key).ToString(), item.GetProperty(key).ToString());
        }
    }

    [Fact]
    public async Task A_first_draft_has_no_publisher_or_live_number()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var empty = Form.Create(new FormCreateArgs(world.Tenants[0].Id, "First draft"));
        db.Add(empty);
        await db.SaveChangesAsync(Cancellation);
        var path = $"/api/forms/{empty.Id}";
        var initial = await editor.GetFromJsonAsync<JsonElement>(path, Cancellation);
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
        foreach (var size in new[] { 1, 12 })
        {
            using var counter = new StatementCounter([services.GetRequiredService<AppDbContext>()]);
            var result = await services.GetRequiredService<IMediator>().Send(new ListFormsQuery(1, size, "draft-"), Cancellation);
            Assert.True(result.IsSuccess);
            Assert.Equal(size, result.Value.Items.Count);
            Assert.Equal(12, result.Value.TotalRecords);
            Assert.Equal(created.AsEnumerable().Reverse().Take(size), result.Value.Items.Select(item => item.Id));
            Assert.All(result.Value.Items, form => Assert.Equal(1, form.ActiveNumber));
            Assert.Equal(2, counter.Count);
        }
    }

    [Fact]
    public async Task A_legacy_edit_outside_the_draft_depth_limit_still_allows_form_reads()
    {
        await using var own = await OwnDatabaseWebHost.StartAsync();
        var world = await own.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var path = await CreateFormAsync(editor, services: own.Services);
        await SaveVersionAsync(editor, path, EDITED);
        using var scope = own.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await NumberFormDefinitionsTests.MigrateExpansionAsync(db);
        var deep = """{"legacy":""" + new string('[', 70) + "0" + new string(']', 70) + "}";
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"FormDefinitions\" SET \"JsonData\"=CAST({deep} AS json) WHERE \"FormId\"={FormId(path)}", Cancellation);
        await db.Database.MigrateAsync(Cancellation);
        await AssertFormReadsAsync(editor, path, true);
    }

    [Fact]
    public async Task Form_reads_compare_the_draft_to_the_live_definition()
    {
        using var client = await EditorAsync();
        var path = await CreateFormAsync(client);
        await AssertFormReadsAsync(client, path, false);
        await SaveVersionAsync(client, path, EDITED);
        await AssertFormReadsAsync(client, path, true);
        using var restored = await client.PutAsJsonAsync(path + "/draft", new { jsonData = """{"pages":[], "title":"Live"}""" }, Cancellation);
        restored.EnsureSuccessStatusCode();
        await AssertFormReadsAsync(client, path, false);
    }

    private static async Task AssertFormReadsAsync(HttpClient client, string path, bool pending)
    {
        var form = await client.GetFromJsonAsync<JsonElement>(path, Cancellation);
        var page = await client.GetFromJsonAsync<JsonElement>("/api/forms?search=" + form.GetProperty("name").GetString(), Cancellation);
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        foreach (var read in new[] { form, item })
        {
            Assert.Equal(1, read.GetProperty("activeNumber").GetInt32());
            Assert.Equal(DateTimeKind.Utc, read.GetProperty("publishedAt").GetDateTime().Kind);
            Assert.Equal(JsonValueKind.Null, read.GetProperty("publishedBy").ValueKind);
            Assert.Equal(pending, read.GetProperty("hasUnpublishedChanges").GetBoolean());
        }
    }
}
