using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.UseCases.Submissions.Stats;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests.FeatureFlows.Forms;

[Collection(nameof(EndatixIntegrationTestCollection))]
[Trait("Category", "FeatureFlow")]
[Trait("Priority", "P1")]
public sealed class SubmissionStatsFlowTests(EndatixIntegrationWebHostFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Counts_visible_production_submissions_across_definitions_by_persisted_completion()
    {
        // Arrange
        var world = await fixture.PrepareWorldAsync(IntegrationWorldOptions.MultiTenant, Ct);
        using var owner = await world.AsAsync(TestPersona.TenantAdmin, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        using var stranger = await world.AsAsync(TestPersona.TenantAdmin, tenantIndex: 1, mode: IntegrationAuthMode.SyntheticJwt, cancellationToken: Ct);
        var form = "/api/forms/" + await CreateAsync(owner, "/api/forms", new
        {
            name = "Synthetic workshop",
            isEnabled = true,
            formDefinitionSchema = new { title = "First" }
        });
        var submissions = form + "/submissions";
        var url = submissions + "/stats";
        Assert.Equal(new SubmissionStats(0, 0), await owner.GetFromJsonAsync<SubmissionStats>(url, Ct));
        await CreateAsync(owner, submissions, new { isComplete = true, jsonData = "{}" });
        await CreateAsync(owner, form + "/definitions", new { isDraft = false, jsonData = """{"title":"Second"}""" });
        await CreateAsync(owner, submissions, new { isComplete = false, collectionOutcome = "screen_out", jsonData = "{}" });
        var test = await CreateAsync(owner, submissions, new { isComplete = true, jsonData = "{}" });
        using var marked = await owner.PatchAsJsonAsync($"{submissions}/{test}/test", new { isTest = true }, Ct);
        marked.EnsureSuccessStatusCode();
        var deleted = await CreateAsync(owner, submissions, new { isComplete = false, jsonData = "{}" });
        using var removed = await owner.DeleteAsync($"{submissions}/{deleted}", Ct);
        removed.EnsureSuccessStatusCode();

        // Act
        var counts = await owner.GetFromJsonAsync<JsonElement>(url, Ct);
        using var inaccessible = await stranger.GetAsync(url, Ct);

        // Assert
        Assert.Equal(2, counts.GetProperty("total").GetInt32());
        Assert.Equal(1, counts.GetProperty("complete").GetInt32());
        Assert.Equal(1, counts.GetProperty("incomplete").GetInt32());
        Assert.Equal(3, counts.EnumerateObject().Count());
        Assert.Equal(HttpStatusCode.NotFound, inaccessible.StatusCode);
    }

    private static async Task<string> CreateAsync(HttpClient owner, string path, object body)
    {
        using var response = await owner.PostAsJsonAsync(path, body, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString()!;
    }
}
