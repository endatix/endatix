using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task Queued_check_allows_inline_publication_and_both_form_reads_show_its_version()
    {
        await using var own = await OwnDatabaseWebHost.StartAsync();
        var world = await own.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var editor = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(editor, services: own.Services);
        await using var factory = new EndatixWebApplicationFactory(own.Database.ConnectionString, own.Database.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnablePublication(b, true);
            b.UseSetting("Endatix:Forms:DefinitionDeprecationUtc", "2020-01-01T00:00:00Z");
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        await SaveVersionAsync(client, form, EDITED);
        var check = await StartCheckAsync(client, form);
        var pending = await client.GetFromJsonAsync<JsonElement>(check, Cancellation);
        Assert.Equal("queued", pending.GetProperty("status").GetString());
        using var publish = await client.PutAsJsonAsync($"{form}/definition", new { isDraft = false, jsonData = EDITED }, Cancellation);
        publish.EnsureSuccessStatusCode();
        Assert.Equal("@1577836800", Assert.Single(publish.Headers.GetValues("Deprecation")));
        await AssertMixedWriterNumberAsync(client, form, 2);
        var detail = await client.GetFromJsonAsync<JsonElement>(form, Cancellation);
        Assert.False(detail.GetProperty("hasUnpublishedChanges").GetBoolean());
        var frozen = await client.GetFromJsonAsync<JsonElement>(check, Cancellation);
        Assert.Equal("check", frozen.GetProperty("mode").GetString());
        Assert.Equal("queued", frozen.GetProperty("status").GetString());
    }
}
