using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Repositories;
using Endatix.Infrastructure.Tests.Features.Outbox;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Tests.Data;

public sealed class PublishedDraftProjectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActiveNumberAsync_MaterializedFormUsesThePublishedOrdinalOnlyWhenItHasAnActiveDefinition(bool published)
    {
        using var db = AppDbContextModelInspectionFactory.CreatePostgreSqlAppDbContext();
        var drafts = new FormDraftRepository(db, new UniqueConstraintViolationChecker());
        var form = Form.Create(42, new FormCreateArgs(1, "Survey"));
        if (published)
        {
            form.Publish(FormDefinition.FromDraft(form, new(7, 3, """{"n":1e+02}"""), new(DateTime.UnixEpoch, null)), null);
        }

        var number = await drafts.ActiveNumberAsync(form, TestContext.Current.CancellationToken);

        number.Should().Be(published ? 7 : null);
    }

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
