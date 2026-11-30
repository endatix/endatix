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
            const string json = """{"n":1e+02}""";
            var draft = new PublishedDraft(7, 3, json, Core.Versioning.CanonicalSurveyJson.Hash(json));
            form.Publish(FormDefinition.FromDraft(form, draft, new(DateTime.UnixEpoch, null)), null);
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
        var draftRead = db.Forms.AsNoTracking().Where(f => f.Id == 9).Select(Form.DraftOwnerProjection).ToQueryString();

        sql.Should().Contain("PublishedJson").And.Contain("JsonData");
        sql.Should().NotContain("WebHookSigningJson").And.NotContain("WebHookVersion");
        draftRead.Should().Contain("PublishedJson").And.Contain("ActiveDefinitionId");
        draftRead.Should().NotContain("WebHookSigningJson").And.NotContain("WebHookVersion");
    }
}
