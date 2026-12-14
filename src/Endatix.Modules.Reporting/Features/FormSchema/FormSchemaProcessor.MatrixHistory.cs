using Endatix.Modules.Reporting.Features.FormSchema.Codebook;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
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
            var history = await new FormSchemaHistory(appDbContext).HistoricalDefinitionsAsync(existing, ct);
            if (history is null)
            {
                throw;
            }

            PersistedSchemaJson stored = new(existing.FlatteningMap, existing.Codebook);
            return Compiling(rebuild.Target, () => rebuild.Definition.Compiler.CompileMergeWithHistory(rebuild.Definition.Json, stored, history));
        }
    }
}
