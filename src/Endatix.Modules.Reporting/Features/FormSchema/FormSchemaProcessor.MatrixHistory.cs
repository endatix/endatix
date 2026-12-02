using Endatix.Infrastructure.Data;
using Endatix.Modules.Reporting.Features.FormSchema.Codebook;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Microsoft.EntityFrameworkCore;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Features.FormSchema;

internal sealed partial class FormSchemaProcessor
{
    private sealed record CompilePlan(SchemaRebuild Rebuild, FormSchemaEntity? Existing, FormSchemaCompileMode Mode);

    /// <summary>
    /// Compiles, and when a merge refuses because a stored unmarked matrix book can't be proven, retries once with
    /// the form's revision history loaded. The writer before typed matrix codes stored only a label and an ordinal,
    /// so the typed code behind each stored ID is unknown. Never guesses them from today's definition: when the
    /// history can't be trusted, the refusal stands.
    /// </summary>
    private async Task<FormSchemaCompileResult> CompileWithHistoryIfNeededAsync(CompilePlan plan, CancellationToken ct)
    {
        var (rebuild, existing, mode) = plan;
        try
        {
            return Compiling(rebuild.Target, () => Compile(rebuild, existing, mode));
        }
        catch (MatrixHistoryRequiredException) when (mode == FormSchemaCompileMode.Merge && existing is not null)
        {
            var history = await LoadRevisionHistoryAsync(existing, ct);
            if (history is null)
            {
                throw;
            }

            PersistedSchemaJson stored = new(existing.FlatteningMap, existing.Codebook);
            return Compiling(rebuild.Target, () => compiler.CompileMergeWithHistory(rebuild.Definition.Json, stored, history));
        }
    }

    private async Task<MatrixRevisionHistory?> LoadRevisionHistoryAsync(FormSchemaEntity schema, CancellationToken ct)
    {
        var versions = appDbContext.FormDefinitions.AsNoTracking()
            .IgnoreQueryFilters([EndatixQueryFilterNames.SoftDelete])
            .Where(definition => definition.TenantId == schema.TenantId && definition.FormId == schema.FormId &&
                definition.Id <= schema.FormDefinitionRevision);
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
