using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.UseCases.FormPublications;
using Endatix.Infrastructure.Data;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

public sealed partial class FormDraftFlowTests
{
    [Theory]
    [InlineData("check", true)]
    [InlineData("inline", false)]
    [InlineData("jobs", true)]
    [InlineData("legacy", true)]
    public async Task A_refused_definition_check_rolls_back_custom_writes_and_keeps_its_finding(string delivery, bool save)
    {
        using var editor = await EditorAsync();
        var path = await CreateFormAsync(editor);
        var original = await editor.GetFromJsonAsync<JsonElement>(path, Cancellation);
        var options = new RefusalOptions(save, Blocking: delivery is "check" or "jobs");
        await using var factory = new EndatixWebApplicationFactory(fixture.Database.ConnectionString, fixture.Provider);
        await using var host = factory.WithWebHostBuilder(b =>
        {
            EnableLegacyPublishing(b);
            EnablePublication(b, delivery == "jobs");
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton(options).AddScoped<IFormPublicationStage, RefusingCheckWithWrite>();
                ConfigureFollowUpConnection(s);
            });
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = editor.DefaultRequestHeaders.Authorization;
        if (delivery != "legacy")
        {
            await SaveVersionAsync(client, path, EDITED);
        }
        var before = await PublicationRowsAsync(host.Services, path);

        await AssertRefusalAsync(client, path, (delivery, host.Services));

        var current = await client.GetFromJsonAsync<JsonElement>(path, Cancellation);
        Assert.Equal(original.GetProperty("name").GetString(), current.GetProperty("name").GetString());
        Assert.Equal(before, await PublicationRowsAsync(host.Services, path));
    }

    private static async Task AssertRefusalAsync(HttpClient client, string path, (string Delivery, IServiceProvider Services) setup)
    {
        if (setup.Delivery == "legacy")
        {
            using var rejected = await client.PutAsJsonAsync(path + "/definition", new { isDraft = false, jsonData = EDITED }, Cancellation);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Contains("Review this finding.", await rejected.Content.ReadAsStringAsync(Cancellation));
            return;
        }
        var receipt = setup.Delivery switch
        {
            "check" => await PollAsync(client, await StartCheckAsync(client, path)),
            "jobs" => await PublishViaJobsAsync(client, path, setup.Services),
            _ => await PublishWithRetriesAsync(client, path, "publish")
        };
        Assert.Equal("refused", receipt.GetProperty("status").GetString());
        var report = receipt.GetProperty("findings");
        var finding = Assert.Single(report.GetProperty("findings").EnumerateArray(), f => f.GetProperty("key").GetString() == "review-check");
        Assert.Equal("Review this finding.", finding.GetProperty("message").GetString());
        Assert.Equal(receipt.GetProperty("draftVersion").GetString(), report.GetProperty("draftVersion").GetString());
        Assert.Equal(JsonValueKind.Null, receipt.GetProperty("committedAt").ValueKind);
    }

    private sealed record RefusalOptions(bool Save, bool Blocking);

    private sealed class RefusingCheckWithWrite(AppDbContext db, RefusalOptions options) : IFormPublicationStage
    {
        public PublicationPhase Phase => PublicationPhase.BeforeCommit;
        public int Order => 1;

        public async Task<Result<FormCheckReport?>> RunAsync(FormPublication publication, CancellationToken cancellationToken)
        {
            var form = await db.Forms.SingleAsync(f => f.Id == publication.FormId, cancellationToken);
            form.Name = "Check write";
            if (options.Save)
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            var finding = new FormCheckFinding("review-check", "review-check", options.Blocking ? "error" : "warning",
                options.Blocking, !options.Blocking, "Review this finding.", new());
            return new FormCheckReport(publication.DraftVersion.ToString(CultureInfo.InvariantCulture), publication.ContentHash,
                options.Blocking ? "block" : "warn", [finding]);
        }
    }
}
