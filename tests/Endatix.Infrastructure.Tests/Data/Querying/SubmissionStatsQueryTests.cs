using Ardalis.Specification.EntityFrameworkCore;
using Endatix.Core.UseCases.Submissions.Stats;
using Endatix.Infrastructure.Tests.Features.Outbox;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Tests.Data.Querying;

public sealed class SubmissionStatsQueryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Projection_BothProviders_AggregatesWithoutReadingAnswerDocuments(bool sqlServer)
    {
        // Arrange
        using var db = sqlServer ? AppDbContextModelInspectionFactory.CreateSqlServerAppDbContext()
            : AppDbContextModelInspectionFactory.CreatePostgreSqlAppDbContext();
        var query = SpecificationEvaluator.Default.GetQuery(db.Forms.AsQueryable(), new SubmissionStatsSpec(22, 91));

        // Act
        var sql = query.ToQueryString();

        // Assert
        sql.Should().ContainEquivalentOf("COUNT(").And.Contain("IsComplete").And.Contain("IsTestSubmission")
            .And.Contain("TenantId").And.Contain("IsDeleted").And.NotContain("JsonData");
    }
}
