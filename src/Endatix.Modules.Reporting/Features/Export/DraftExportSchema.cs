using Endatix.Core.UseCases.FormDrafts;
using Endatix.Modules.Reporting.Features.FormSchema;
using Endatix.Modules.Reporting.Features.FormSchema.Codebook;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Features.Export;

internal sealed class DraftExportSchema(ExportSchemas schemas, FormSchemaHistory history)
{
    // The dialog already reports MaxQuestions as a warning. Check names beyond it,
    // keeping the compiler's bounds on generated columns, choices and nested loops.
    private readonly FormSchemaCompiler _compiler = new(SchemaCompilationLimits.Default with { MaxQuestions = int.MaxValue });

    internal async Task<FormSchemaEntity> ReadAsync(FormCheckInput input, CancellationToken ct)
    {
        var stored = await schemas.GetAsync(input.TenantId, input.FormId, ct);
        var definition = input.Definition.GetRawText();
        var result = stored is not null && await history.HasRealSubmissionsAsync(input.TenantId, input.FormId, ct)
            ? await MergeAsync(definition, stored, ct) : _compiler.CompilePersisted(definition);
        FormSchemaEntity snapshot = new(input.TenantId, input.FormId, Math.Max(1, input.DraftVersion),
            result.FlatteningMapJson, result.CodebookJson, result.LocalesJson);
        // Uncoded, as before main added special choice codes; SavedExportNameChecks applies each format's settings.
        var codebook = await schemas.CodebookAsync(snapshot, codes: null, ct);
        return ExportSchemas.WithCodebook(snapshot, codebook.Value);
    }

    private async Task<FormSchemaCompileResult> MergeAsync(string definition, FormSchemaEntity stored, CancellationToken ct)
    {
        try
        {
            return _compiler.CompilePersisted(definition, stored.FlatteningMap, stored.Codebook);
        }
        catch (MatrixHistoryRequiredException)
        {
            var versions = await history.HistoricalDefinitionsAsync(stored, ct);
            if (versions is null)
            {
                throw;
            }
            return _compiler.CompileMergeWithHistory(definition, new(stored.FlatteningMap, stored.Codebook), versions);
        }
    }
}
