using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Reporting.Persistence;
using MediatR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Fact]
    public async Task Draft_checks_run_without_reporting_and_leave_export_names_unchecked()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var scope = world.Services.CreateScope();
        var services = scope.ServiceProvider;
        var definition = JsonSerializer.Deserialize<JsonElement>("""{"pages":[{"elements":[{"type":"text","name":"Id"}]}]}""");
        var input = new FormCheckInput(world.Tenants[0].Id, 1, 0, "frozen", definition);

        // Act
        var report = await services.GetRequiredService<ISender>().Send(new CheckFormDefinition(input, FormCheckStage.Draft), Cancellation);

        // Assert
        services.GetService<IReportingDbContext>().Should().BeNull();
        report.Value.Outcome.Should().Be("pass");
        report.Value.Findings.Should().ContainSingle().Which.Key.Should().Be("export/not-checked:");
    }

    [Fact]
    public async Task Repeated_checks_report_each_duplicate_generated_key_in_the_saved_draft()
    {
        // Arrange
        using var editor = await EditorAsync();
        var form = await CreateFormAsync(editor);
        var jsonData = """
            {"elements":[{"type":"matrix","name":"m","rows":["r","r"]},{"type":"text","name":"x"},
                         {"type":"text","name":"x"},{"type":"missingWidget","name":"unsupported"}]}
            """;
        await ObserveBaselineAsync(editor, form);
        using var saved = await editor.PutAsJsonAsync(form + "/draft", new { jsonData }, Cancellation);
        saved.EnsureSuccessStatusCode();
        var draft = await saved.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
        editor.DefaultRequestHeaders.IfMatch.Clear();

        // Act
        var first = await CheckAsync(editor, form);
        var second = await CheckAsync(editor, form);

        // Assert
        first.GetProperty("draftVersion").GetString().Should().Be("2");
        first.GetProperty("contentHash").GetString().Should().Be(draft.GetProperty("contentHash").GetString());
        first.GetProperty("outcome").GetString().Should().Be("block");
        var findings = first.GetProperty("findings").EnumerateArray().ToArray();
        findings.Count(f => f.GetProperty("code").GetString() == "column/duplicate-key").Should().Be(2);
        var unknown = findings.Single(f => f.GetProperty("code").GetString() == "element/unknown-type");
        unknown.GetProperty("severity").GetString().Should().Be("warning");
        unknown.GetProperty("blocking").GetBoolean().Should().BeFalse();
        unknown.GetProperty("requiresAck").GetBoolean().Should().BeTrue();
        first.GetRawText().Should().Be(second.GetRawText());
    }

    private static async Task<JsonElement> CheckAsync(HttpClient editor, string form)
    {
        using var response = await editor.PostAsJsonAsync(form + "/draft/checks", new { }, Cancellation);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(Cancellation);
    }

    [Fact]
    public async Task Check_resolves_the_tenants_component_json_name_and_keeps_nested_locations()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Cancellation);
        using var owner = await world.AsAsync(TestPersona.Creator, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        using var scope = world.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.CustomQuestions.Add(new(world.Tenants[0].Id, "Display name", """{"name":"own","title":"Own","questionJSON":{"type":"text"}}"""));
        db.CustomQuestions.Add(new(world.Tenants[1].Id, "Other display", """{"name":"other","title":"Other","questionJSON":{"type":"text"}}"""));
        await db.SaveChangesAsync(Cancellation);
        var form = await CreateFormAsync(owner);
        var jsonData = """
            {"pages":[{"name":"p/1","elements":[{"type":"paneldynamic","name":"p~2","templateElements":[
                {"type":"own","name":"a"},{"type":"richtexteditor","name":"b"},{"type":"audiorecorder","name":"c"},
                {"type":"dragcategorize","name":"d"},{"type":"imagemap","name":"e"},{"type":"other","name":"f"}]}]}]}
            """;
        await ObserveBaselineAsync(owner, form);
        using var saved = await owner.PutAsJsonAsync(form + "/draft", new { jsonData }, Cancellation);
        saved.EnsureSuccessStatusCode();
        owner.DefaultRequestHeaders.IfMatch.Clear();

        // Act
        var report = await CheckAsync(owner, form);

        // Assert
        var findings = report.GetProperty("findings").EnumerateArray();
        var unknown = findings.Single(f => f.GetProperty("code").GetString() == "element/unknown-type");
        unknown.GetProperty("path").GetProperty("element").GetString().Should()
            .Be("/pages/name:p~11/elements/name:p~02/templateElements/name:f");
        report.GetProperty("outcome").GetString().Should().Be("warn");
        (await db.FormDraftOperations.CountAsync(row => row.FormId == FormId(form), Cancellation)).Should().Be(2);
    }

    [Fact]
    public async Task A_host_without_the_required_check_refuses_to_start()
    {
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Database.Provider);
        await using var custom = factory.WithWebHostBuilder(host =>
            host.ConfigureTestServices(services => services.RemoveAll<IFormDefinitionCheck>()));

        var start = () => custom.CreateClient();

        start.Should().Throw<InvalidOperationException>().WithMessage("*column/duplicate-key*");
    }
}
