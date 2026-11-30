using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Endatix.IntegrationTests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData(false, "panel")]
    [InlineData(true, "panel")]
    [InlineData(false, "key")]
    [InlineData(true, "value")]
    [InlineData(true, "driver")]
    [InlineData(false, "driver")]
    public async Task Unpublishable_surveys_remain_draftable_and_refuse_with_actionable_findings(bool jobs, string content)
    {
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.SingleTenant, Cancellation);
        using var admin = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Cancellation);
        var form = await CreateFormAsync(admin);
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnablePublication(b, jobs);
            b.UseSetting("Endatix:FeatureFlags:ReportingModule", "true");
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        using var format = await client.PostAsJsonAsync("/api/settings/export-formats",
            new { name = "Saved checked CSV", exportTarget = "Submissions", deliveryFormat = "Csv", profile = "Shoji" }, Cancellation);
        format.EnsureSuccessStatusCode();
        var json = CheckedSurvey(content);
        await SaveVersionAsync(client, form, json);
        var persisted = await client.GetFromJsonAsync<JsonElement>(form + "/draft", Cancellation);
        Assert.Equal(json, persisted.GetProperty("jsonData").GetString());
        Assert.EndsWith("Z", persisted.GetProperty("lastModifiedAt").GetString());
        var result = await RunCheckedPublicationAsync(client, form, (host.Services, jobs));
        Assert.Equal("refused", result.GetProperty("status").GetString());
        AssertBlockingFindings(result, content);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, (await db.Forms.FindAsync([FormId(form)], Cancellation))!.Revision);
        Assert.False(await db.OutboxMessages.AnyAsync(e => e.EventType == "form.definition.updated", Cancellation));
    }

    private static void AssertBlockingFindings(JsonElement result, string content)
    {
        var findings = result.GetProperty("findings").GetProperty("findings").EnumerateArray().ToList();
        if (content is "panel" or "driver")
        {
            Assert.Equal(2, findings.Count(f => f.GetProperty("code").GetString() == "panel/duplicate-value-name"));
            Assert.Contains(findings, f => f.GetProperty("code").GetString() == "element/unknown-type");
            Assert.Contains(findings, f => f.GetProperty("key").GetString() == "export/check-incomplete:DuplicatePanelValueName");
            if (content == "driver")
            {
                Assert.Contains(findings, f => f.GetProperty("code").GetString() == "definition/nul-character");
                Assert.Contains(findings, f => f.GetProperty("key").GetString() == "panel/duplicate-value-name:/elements/name:first/valueName");
                Assert.Contains(findings, f => f.GetProperty("key").GetString() == "element/unknown-type:/elements/name:other/type");
            }
        }
        else
        {
            Assert.Contains(findings, f => f.GetProperty("code").GetString() == "definition/nul-character" &&
                f.GetProperty("blocking").GetBoolean() && !f.GetProperty("requiresAck").GetBoolean());
            Assert.Contains(findings, f => f.GetProperty("code").GetString() == "element/unknown-type");
        }
    }

    private static string CheckedSurvey(string kind) => kind switch
    {
        "driver" => CheckedSurvey("panel").Replace("\"picked\"", "\"pi\\u0000cked\"", StringComparison.Ordinal)
            .Replace("\"name\":\"second\"", "\"name\":\"se\\u0000cond\"", StringComparison.Ordinal),
        "panel" => """
            {"elements":[{"type":"checkbox","name":"driver","valuePropertyName":"picked","choices":["a"]},
              {"type":"paneldynamic","name":"first","valueName":"driver","templateElements":[{"type":"text","name":"x"}]},
              {"type":"paneldynamic","name":"second","valueName":"driver","templateElements":[{"type":"text","name":"y"}]},
              {"type":"unknown","name":"other"}]}
            """,
        "key" => """{"metadata":[{"or\u0000der":"valid"}],"elements":[{"name":"sibling","type":"unknown"}]}""",
        _ => """{"title":"keep\u0000me","elements":[{"name":"sibling","type":"unknown"}]}"""
    };

    private static async Task<JsonElement> RunCheckedPublicationAsync(HttpClient client, string form, (IServiceProvider Services, bool Jobs) host)
    {
        using var accepted = await StartAsync(client, form);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var work = BackgroundWork.Of(host.Services);
        if (host.Jobs)
        {
            await work.StartJobsAsync(Cancellation);
        }
        try
        {
            return await PollAsync(client, accepted.Headers.Location!);
        }
        finally
        {
            if (host.Jobs)
            {
                await work.StopAsync(Cancellation);
            }
        }
    }
}
