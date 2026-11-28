using Endatix.Modules.Reporting.Features.FormSchema.Codebook;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Features.FormSchema;

internal sealed partial class FormSchemaProcessor
{
    private sealed record CompilePlan(SchemaRebuild Rebuild, FormSchemaEntity? Existing, FormSchemaCompileMode Mode);

    private async Task<FormSchemaCompileResult> CompileWithHistoryIfNeededAsync(CompilePlan plan, CancellationToken ct)
    {
        var (rebuild, existing, mode) = plan;
        try
        {
            return Compiling(rebuild.Target, () => Compile(rebuild, existing, mode));
        }
        catch (LegacyMatrixSourceRequiredException) when (mode == FormSchemaCompileMode.Merge && existing is not null)
        {
            var history = await new FormSchemaHistory(appDbContext).HistoricalDefinitionsAsync(existing, ct);
            if (history is null)
            {
                throw;
            }

            PersistedSchemaJson stored = new(existing.FlatteningMap, existing.Codebook);
            return Compiling(rebuild.Target, () => rebuild.Definition.Compiler.CompileLegacyMerge(rebuild.Definition.Json, stored, history));
        }
    }
}
