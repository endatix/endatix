using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.Submissions.Stats;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Multitenancy;
using Endatix.IntegrationTests.Shared;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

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
        var formId = await CreateAsync(owner, "/api/forms", new
        {
            name = "Synthetic workshop",
            isEnabled = true,
            formDefinitionSchema = new { title = "First" }
        });
        var form = $"/api/forms/{formId}";
        var submissions = form + "/submissions";
        var url = submissions + "/stats";
        Assert.Equal(new SubmissionStats(0, 0), await owner.GetFromJsonAsync<SubmissionStats>(url, Ct));
        await CreateAsync(owner, submissions, new { isComplete = true, jsonData = "{}" });
        var active = await CreateAsync(owner, form + "/definitions", new { isDraft = false, jsonData = """{"title":"Second"}""" });
        await CreateAsync(owner, submissions, new { isComplete = false, collectionOutcome = "screen_out", jsonData = "{}" });
        var test = await CreateAsync(owner, submissions, new { isComplete = true, jsonData = "{}" });
        using var marked = await owner.PatchAsJsonAsync($"{submissions}/{test}/test", new { isTest = true }, Ct);
        marked.EnsureSuccessStatusCode();
        var deleted = await CreateAsync(owner, submissions, new { isComplete = false, jsonData = "{}" });
        using var removed = await owner.DeleteAsync($"{submissions}/{deleted}", Ct);
        removed.EnsureSuccessStatusCode();
        await SeedProductionRowsAsync(world, long.Parse(formId), long.Parse(active));

        // Act
        var counts = await owner.GetFromJsonAsync<JsonElement>(url, Ct);
        using var inaccessible = await stranger.GetAsync(url, Ct);

        // Assert
        Assert.Equal(10_000, counts.GetProperty("total").GetInt32());
        Assert.Equal(3_334, counts.GetProperty("complete").GetInt32());
        Assert.Equal(6_666, counts.GetProperty("incomplete").GetInt32());
        Assert.Equal(3, counts.EnumerateObject().Count());
        Assert.Equal(HttpStatusCode.NotFound, inaccessible.StatusCode);
        await AssertAggregateReadAsync(world, long.Parse(formId));
    }

    private static async Task SeedProductionRowsAsync(IntegrationTestWorld world, long formId, long definitionId)
    {
        await using var scope = world.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // One complete on the old definition and one screen-out on the current one already exist.
        foreach (var batch in Enumerable.Range(0, 9_998).Chunk(500))
        {
            foreach (var i in batch)
            {
                var row = Submission.Create(new SubmissionCreateArgs(world.Tenants[0].Id, formId, definitionId,
                    """{"synthetic":"stats fixture"}""", IsComplete: i % 3 == 0));
                row.ClearDomainEvents();
                db.Submissions.Add(row);
            }
            await db.SaveChangesAsync(Ct);
            db.ChangeTracker.Clear();
        }
    }

    private static async Task AssertAggregateReadAsync(IntegrationTestWorld world, long formId)
    {
        await using var scope = world.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        ((TenantContext)services.GetRequiredService<ITenantContext>()).SetTenant(world.Tenants[0].Id);
        using var statements = new StatementCounter([services.GetRequiredService<AppDbContext>()]);
        var stats = await services.GetRequiredService<IMediator>().Send(new ReadSubmissionStats(formId), Ct);
        Assert.Equal(new SubmissionStats(10_000, 3_334), stats.Value);
        var sql = Assert.Single(statements.Commands);
        Assert.Contains("COUNT(", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("JsonData", sql, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> CreateAsync(HttpClient owner, string path, object body)
    {
        using var response = await owner.PostAsJsonAsync(path, body, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetString()!;
    }
}
