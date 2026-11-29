using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task The_version_returned_at_creation_starts_and_reads_the_grouped_check_without_publishing()
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableInline(b);
            b.UseSetting("Endatix:FeatureFlags:ReportingModule", "true");
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        await AddCheckFormatsAsync(client, "Csv", "Json", "Xlsx");
        var created = await CreateDraftResponseAsync(client, new
        {
            name = "Created preview",
            isEnabled = true,
            formDefinitionJsonData = """{"pages":[{"name":"one","elements":[{"type":"text","name":"Id"}]}]}"""
        });
        Assert.Equal(JsonValueKind.Null, created.GetProperty("activeDefinitionId").ValueKind);
        Assert.Equal("1", created.GetProperty("draftVersion").GetString());
        var form = $"/api/forms/{created.GetProperty("id").GetString()}";
        client.DefaultRequestHeaders.IfMatch.ParseAdd($"\"{created.GetProperty("draftVersion").GetString()}\"");
        var latest = form + "/publications/latest-check";
        using var absent = await client.GetAsync(latest, Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        var location = await StartCheckAsync(client, form);
        var item = await PollAsync(client, location);
        Assert.Equal("checked", item.GetProperty("status").GetString());
        Assert.Equal("check", item.GetProperty("mode").GetString());
        var group = AssertGroupedClashes(item);
        var read = await client.GetFromJsonAsync<JsonElement>(latest, Cancellation);
        Assert.Equal(item.GetProperty("id").GetString(), read.GetProperty("id").GetString());
        Assert.Equal(group, AssertGroupedClashes(read));
        using var live = await client.GetAsync(form + "/definition", Cancellation);
        Assert.Equal(HttpStatusCode.NotFound, live.StatusCode);
        TestContext.Current.TestOutputHelper!.WriteLine($"201 {created}; 202 {location}; 200 item+latest {item.GetProperty("id")}: {group}, seven findings; live 404.");
    }
}
