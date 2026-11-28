using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Reporting.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

public sealed partial class ScenarioCsvExportFlowTests
{
    [Theory]
    [InlineData("s--min", true)]
    [InlineData("unrelated", false)]
    public async Task Publication_check_agrees_with_saved_csv_download_without_preparing_rows(string question, bool collision)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        var world = await host.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant with { DefaultPassword = SEED_PASSWORD }, ct);
        using var client = await world.AsAsync(TestPersona.TenantAdmin, cancellationToken: ct);
        ScenarioApi api = new(client, ct);
        var definition = $$"""{"pages":[{"elements":[{"type":"slider","name":"s","sliderType":"range"},{"type":"text","name":"{{question}}"}]}]}""";
        var id = await PrepareHistoricalFormAsync(api);
        using var format = await client.PostAsJsonAsync("/api/settings/export-formats",
            new { name = "Paired CSV", exportTarget = "Submissions", deliveryFormat = "Csv", profile = "Shoji" }, ct);
        format.EnsureSuccessStatusCode();
        var formatId = (await format.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString();
        using var scope = host.Services.CreateScope();
        var formId = long.Parse(id, CultureInfo.InvariantCulture);
        var input = new FormCheckInput(world.Tenants[0].Id, formId, 0, "", JsonSerializer.Deserialize<JsonElement>(definition));
        var db = scope.ServiceProvider.GetRequiredService<IReportingDbContext>();
        var before = await ReadbackAsync(db, formId, client);

        // Act
        var report = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new CheckFormDefinition(input, FormCheckStage.Publication), ct);
        var repeated = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new CheckFormDefinition(input, FormCheckStage.Publication), ct);
        var after = await ReadbackAsync(db, formId, client);
        await api.PublishDefinitionAsync(id, definition);
        await api.SubmitCompleteAsync(id, """{"s":[1,5]}""");
        await api.PostOkAsync($"/api/forms/{id}/reporting/compile-schema", new { });
        await api.PostOkAsync($"/api/forms/{id}/submissions/backfill", new { force = true });
        using var download = await client.PostAsJsonAsync($"/api/forms/{id}/submissions/export", new { exportFormatId = formatId }, ct);

        // Assert
        after.Should().Be(before);
        before.Row.Should().Contain("retained answer");
        before.Map.Should().Contain("historicalOnly");
        JsonSerializer.Serialize(repeated.Value).Should().Be(JsonSerializer.Serialize(report.Value));
        report.IsSuccess.Should().BeTrue();
        await AssertDownloadAsync(download, report.Value.Findings, collision);
    }

    private static async Task<string> PrepareHistoricalFormAsync(ScenarioApi api)
    {
        var id = await api.CreateFormAsync("""{"pages":[{"elements":[{"type":"text","name":"historicalOnly"}]}]}""");
        await api.SubmitCompleteAsync(id, """{"historicalOnly":"retained answer"}""");
        await api.PostOkAsync($"/api/forms/{id}/reporting/compile-schema", new { });
        await api.PostOkAsync($"/api/forms/{id}/submissions/backfill", new { force = true });
        return id;
    }

    private static async Task<(string Map, string Book, string? Row, string Draft)> ReadbackAsync(IReportingDbContext db, long formId, HttpClient client)
    {
        var ct = TestContext.Current.CancellationToken;
        var schema = await db.FormSchemas.AsNoTracking().SingleAsync(s => s.FormId == formId, ct);
        var row = await db.FlattenedSubmissions.AsNoTracking().SingleAsync(s => s.FormId == formId, ct);
        var draft = await client.GetStringAsync($"/api/forms/{formId}/draft", ct);
        return (schema.FlatteningMap, schema.Codebook, row.DataJson, draft);
    }

    private static async Task AssertDownloadAsync(HttpResponseMessage download, IReadOnlyList<FormCheckFinding> findings, bool collision)
    {
        var content = await download.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var names = findings.Where(f => f.Code == "export/name-collision").ToList();
        download.StatusCode.Should().Be(collision ? HttpStatusCode.BadRequest : HttpStatusCode.OK, content);
        if (!collision)
        {
            names.Should().BeEmpty();
            content.Should().Contain("unrelated");
            return;
        }
        var detail = JsonSerializer.Deserialize<JsonElement>(content).GetProperty("detail").GetString();
        var warning = names.Should().ContainSingle().Subject;
        warning.Message.Should().Be($"Paired CSV: {detail}");
        warning.RequiresAck.Should().BeTrue();
        warning.Blocking.Should().BeFalse();
    }
}
