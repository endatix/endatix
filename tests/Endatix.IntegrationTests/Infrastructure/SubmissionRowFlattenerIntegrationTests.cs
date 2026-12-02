using Endatix.IntegrationTests.Shared;
using Endatix.Modules.Reporting.Contracts.Submissions;
using Microsoft.EntityFrameworkCore;
using static Endatix.IntegrationTests.SubmissionFlatteningWorld;

namespace Endatix.IntegrationTests;

/// <summary>
/// The per-submission flatten contract against the database: the query filters that hide a deleted submission or
/// form, and a call that leaves the flattened read model untouched. Unit tests fake the repository, so neither shows.
/// </summary>
[Collection(nameof(DbIntegrationTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
public sealed class SubmissionRowFlattenerIntegrationTests(DbIntegrationFixture fixture)
{
    private readonly SubmissionFlatteningWorld _world = new(fixture);

    [Fact]
    public async Task FlattenAsync_LiveDeletedAndOfDeletedForm_RowOnlyForTheLiveOneAndNothingWritten()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        var seed = await _world.SeedAsync(cancellationToken);
        await using var appDb = _world.CreateAppDbContext();
        await using var reportingDb = _world.CreateReportingDbContext();
        await CreateSchemaRepository(reportingDb).SaveAsync(CompiledSchema(seed), cancellationToken);
        var flattener = CreateRowFlattener(appDb, reportingDb);

        // Act
        var live = await flattener.FlattenAsync(new(TenantId, seed.FormId, seed.Completed1), cancellationToken);
        var deleted = await flattener.FlattenAsync(new(TenantId, seed.FormId, seed.DeletedDraft), cancellationToken);
        await SoftDeleteFormAsync(appDb, seed.FormId, cancellationToken);
        appDb.ChangeTracker.Clear();
        var ofDeletedForm = await flattener.FlattenAsync(new(TenantId, seed.FormId, seed.Completed2), cancellationToken);

        // Assert
        live.Should().NotBeNull();
        live!.Columns.Single(cell => cell.Key == "q1").Should().Match<FlattenedColumnValue>(cell =>
            cell.Label == "Question 1" && cell.Value!.Value.GetString() == "first");
        deleted.Should().BeNull("a soft-deleted submission is hidden");
        ofDeletedForm.Should().BeNull("a submission of a soft-deleted form is hidden");
        reportingDb.ChangeTracker.Clear();
        (await reportingDb.FlattenedSubmissions.IgnoreQueryFilters().AnyAsync(cancellationToken))
            .Should().BeFalse("the contract writes no flattened row or flatten state");
    }
}
