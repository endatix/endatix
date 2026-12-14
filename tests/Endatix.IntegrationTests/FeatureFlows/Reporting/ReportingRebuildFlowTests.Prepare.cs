using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Infrastructure.Data;
using Endatix.Modules.Reporting.Domain;
using Endatix.Modules.Reporting.Features.Rebuilds;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>A Prepare (a rebuild that does not replace) is one call: it compiles the schema it flattens into.</summary>
public sealed partial class ReportingRebuildFlowTests
{
    private const string GERMAN_DEFINITION =
        """{"elements":[{"type":"text","name":"q1","title":{"default":"Q1","de":"F1"}},{"type":"text","name":"q2"}]}""";

    [Fact]
    public async Task A_prepare_compiles_a_definition_edited_since_the_last_compile()
    {
        // Arrange: the definition gains a German title in place, and no compile has run since (the outbox is off).
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture, inlineRebuilds: true);
        var (api, formId) = await SeedAsync(host, new(Complete: 3, Incomplete: 1), ct);
        await api.PutOkAsync($"/api/forms/{formId}/definition", new { isDraft = false, jsonData = GERMAN_DEFINITION });

        // Act
        using var started = await api.StartAsync(formId, new { });

        // Assert
        started.StatusCode.Should().Be(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(ct));
        var view = await started.Content.ReadFromJsonAsync<JsonElement>(ct);
        view.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Completed);
        view.GetProperty("progress").GetProperty("processed").GetInt32().Should().Be(4);
        var locales = await api.LocalesAsync(formId);
        locales.GetProperty("locales").EnumerateArray().Select(locale => locale.GetString()).Should().Contain("de");
    }

    [Fact]
    public async Task A_prepare_whose_compile_clears_the_rows_rebuilds_every_scope()
    {
        // Arrange: only test submissions, all prepared, and an in-place edit since the last compile. A compile without
        // replace then replaces on its own and deletes every row of the form.
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture, inlineRebuilds: true);
        var (api, formId) = await SeedAsync(host, new(Complete: 2, Incomplete: 1), ct);
        await api.PostOkAsync($"/api/forms/{formId}/submissions/backfill", new { batchSize = 500 });
        await api.PostOkAsync($"/api/forms/{formId}/submissions/backfill", new { batchSize = 500, completionScope = "incomplete" });
        await MarkEverySubmissionTestAsync(host, formId, ct);
        await api.PutOkAsync($"/api/forms/{formId}/definition", new { isDraft = false, jsonData = GERMAN_DEFINITION });

        // Act: the Hub's Prepare names only completed submissions.
        using var started = await api.StartAsync(formId, new { scopes = _completedOnly });

        // Assert: the rebuild became a replace over both scopes, so no deleted row is left behind.
        started.StatusCode.Should().Be(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync(ct));
        var view = await started.Content.ReadFromJsonAsync<JsonElement>(ct);
        view.GetProperty("status").GetString().Should().Be(ReportingRebuildStatus.Completed);
        view.GetProperty("mode").GetProperty("replace").GetBoolean().Should().BeTrue();
        view.GetProperty("mode").GetProperty("scopes").EnumerateArray().Select(scope => scope.GetString())
            .Should().Equal(ReportingRebuildScopes.All);
        (await ProcessedRowsAsync(host, formId, ct)).Should().Be(3, "the incomplete submission's row was rebuilt too");
        (await api.ReadinessAsync(formId)).GetProperty("state").GetString().Should().Be(RebuildReadiness.Complete);
    }

    private static async Task MarkEverySubmissionTestAsync(ReportingWebHost host, string formId, CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var app = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = long.Parse(formId);
        await app.Submissions.IgnoreQueryFilters()
            .Where(submission => submission.FormId == id)
            .ExecuteUpdateAsync(set => set.SetProperty(submission => submission.IsTestSubmission, true), ct);
    }
}
