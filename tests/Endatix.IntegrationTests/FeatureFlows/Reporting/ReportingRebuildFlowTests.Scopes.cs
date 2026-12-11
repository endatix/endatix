using System.Net;
using Endatix.Modules.Reporting.Features.Rebuilds;

namespace Endatix.IntegrationTests;

/// <summary>Which scopes a rebuild may walk.</summary>
public sealed partial class ReportingRebuildFlowTests
{
    private static readonly string[] _completedOnly = ["completed"];

    [Fact]
    public async Task A_replace_that_names_only_some_scopes_is_refused_and_deletes_nothing()
    {
        // Arrange: every submission, draft ones included, has a prepared row.
        var ct = TestContext.Current.CancellationToken;
        await using ReportingWebHost host = new(fixture);
        var (api, formId) = await SeedAsync(host, new(Complete: 4, Incomplete: 3), ct);
        await api.PostOkAsync($"/api/forms/{formId}/submissions/backfill", new { batchSize = 500 });
        await api.PostOkAsync($"/api/forms/{formId}/submissions/backfill", new { batchSize = 500, completionScope = "incomplete" });

        // Act: the replace would delete the draft rows and rebuild only the completed ones.
        using var refused = await api.StartAsync(formId, new { replace = true, scopes = _completedOnly });

        // Assert
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync(ct));
        (await ProcessedRowsAsync(host, formId, ct)).Should().Be(7);
        (await RebuildsAsync(host, formId, ct)).Should().Be(0);
        (await api.ReadinessAsync(formId)).GetProperty("state").GetString().Should().Be(RebuildReadiness.Complete);
    }
}
