using Endatix.Infrastructure.Data;
using Endatix.Modules.Reporting.Features.FormSchema.Codebook;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Microsoft.EntityFrameworkCore;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Features.FormSchema;

internal sealed class FormSchemaHistory(AppDbContext appDbContext)
{
    internal Task<bool> HasRealSubmissionsAsync(long tenantId, long formId, CancellationToken cancellationToken) =>
        appDbContext.Submissions
            .AsNoTracking()
            .AnyAsync(
                submission => submission.TenantId == tenantId &&
                              submission.FormId == formId &&
                              !submission.IsTestSubmission,
                cancellationToken);

    internal async Task<MatrixRevisionHistory?> HistoricalDefinitionsAsync(FormSchemaEntity schema, CancellationToken ct)
    {
        var versions = appDbContext.FormDefinitions.AsNoTracking()
            .IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete])
            .Where(d => d.TenantId == schema.TenantId && d.FormId == schema.FormId && d.Id <= schema.FormDefinitionRevision);
        // A schema never updated came from just one definition. A merged schema may retain an older question.
        if (schema.ModifiedAt is null)
        {
            versions = versions.Where(d => d.Id == schema.FormDefinitionRevision);
        }

        var sources = await versions.OrderBy(d => d.Id).Select(d => new { d.Id, d.ModifiedAt, d.JsonData }).ToListAsync(ct);
        if (!sources.Any(d => d.Id == schema.FormDefinitionRevision) || sources.Any(d => d.ModifiedAt is not null))
        {
            return null;
        }

        return new(FormSchemaFlatteningMap.FromJson(schema.FlatteningMap), [.. sources.Select(d => d.JsonData)]);
    }
}
