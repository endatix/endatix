using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests;

public sealed partial class ScenarioCsvExportFlowTests
{
    private static readonly string[] _scopeOther = ["other"];
    private static readonly string[] _scopeAnswerId = ["id"];
    [Fact]
    public async Task Selected_saved_files_use_the_written_names_scope_and_available_locale()
    {
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, ct);
        using var client = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        ScenarioApi api = new(client, ct);
        var formats = await client.GetFromJsonAsync<JsonElement>("/api/settings/export-formats", ct);
        var ids = formats.EnumerateArray().ToDictionary(f => f.GetProperty("wireKey").GetString()!, f => f.GetProperty("id").GetString());
        var form = await api.CreateFormAsync("""
            {"pages":[{"elements":[{"type":"text","name":"id"},{"type":"text","name":"other"}]}]}
            """, [$"export/name-collision:{ids["json"]}/native/__/id", "export/name-collision:legacy/json/id"]);
        await api.SubmitCompleteAsync(form, """{"id":"distinct answer","other":"kept"}""");
        await api.PostOkAsync($"/api/forms/{form}/reporting/compile-schema", new { });
        await api.PostOkAsync($"/api/forms/{form}/submissions/backfill", new { force = true });
        var route = $"/api/forms/{form}/submissions/export";

        using var csv = await client.PostAsJsonAsync(route, new { exportFormatId = ids["csv"] }, ct);
        csv.EnsureSuccessStatusCode();
        var headers = Lines(await csv.Content.ReadAsStringAsync(ct))[0].Split(',');
        headers.Should().Contain("Id").And.Contain("id");
        await CheckJsonAsync(client, route, ids["json"]!);
        await CheckWorksheetAsync(client, route, ids["xlsx"]!);
        await CheckCodebookLocalesAsync(client, route);
    }

    private static async Task CheckJsonAsync(HttpClient client, string route, string id)
    {
        var ct = TestContext.Current.CancellationToken;
        using var clash = await client.PostAsJsonAsync(route, new { exportFormatId = id }, ct);
        clash.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await clash.Content.ReadAsStringAsync(ct)).Should().Contain("Export name 'id'");
        using var scoped = await client.PostAsJsonAsync(route, new { exportFormatId = id, columnScope = _scopeOther }, ct);
        scoped.EnsureSuccessStatusCode();
        var row = (await scoped.Content.ReadFromJsonAsync<JsonElement>(ct))[0];
        row.GetProperty("other").GetString().Should().Be("kept");
        row.EnumerateObject().Count(p => p.Name == "id").Should().Be(1);
    }

    private static async Task CheckCodebookLocalesAsync(HttpClient client, string route)
    {
        var ct = TestContext.Current.CancellationToken;
        using var created = await client.PostAsJsonAsync("/api/settings/export-formats",
            new { name = "localized", exportTarget = "Codebook", deliveryFormat = "Json", profile = "Shoji" }, ct);
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString();
        using var eligible = await client.PostAsJsonAsync(route, new { exportFormatId = id, locale = "default" }, ct);
        eligible.EnsureSuccessStatusCode();
        using var ineligible = await client.PostAsJsonAsync(route, new { exportFormatId = id, locale = "fr" }, ct);
        ineligible.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ineligible.Content.ReadAsStringAsync(ct)).Should().Contain("not available for this form").And.NotContain("Export name");
    }

    private static async Task CheckWorksheetAsync(HttpClient client, string route, string id)
    {
        var ct = TestContext.Current.CancellationToken;
        using var response = await client.PostAsJsonAsync(route, new { exportFormatId = id, columnScope = _scopeAnswerId }, ct);
        response.EnsureSuccessStatusCode();
        using var archive = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync(ct)));
        using var sheet = archive.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var xml = XDocument.Load(sheet);
        var ns = xml.Root!.Name.Namespace;
        var headers = xml.Descendants(ns + "row").First().Descendants(ns + "t").Select(t => t.Value);
        headers.Should().Contain("Id").And.Contain("id").And.NotContain("other");
    }
}
