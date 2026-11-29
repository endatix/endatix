using Endatix.Infrastructure.Data.Repositories;
using Endatix.Infrastructure.Tests.Features.Outbox;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Tests.Data;

public sealed class PublishedDraftProjectionTests
{
    [Theory]
    [InlineData("""{"n":1e+02}""", """{"n":1e+02}""")]
    [InlineData(null, """{"n":100}""")]
    public void Json_UsesExactPublishedTextOrTheLegacyDocument(string? published, string expected)
    {
        var document = new PublishedDraftDocument(9, 1, DateTime.UnixEpoch, null, """{"n":100}""", published);
        document.Json.Should().Be(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Select_SourceAtNumbering_SelectsBothTextRepresentationsAndNoLaterSigningColumns(bool sqlServer)
    {
        using var db = sqlServer ? AppDbContextModelInspectionFactory.CreateSqlServerAppDbContext()
            : AppDbContextModelInspectionFactory.CreatePostgreSqlAppDbContext();

        var sql = PublishedDraftForm.Select(db.Forms.Where(f => f.Id == 9)).ToQueryString();

        sql.Should().Contain("PublishedJson").And.Contain("JsonData");
        sql.Should().NotContain("WebHookSigningJson").And.NotContain("WebHookVersion");
    }
}
