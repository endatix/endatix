using System.Globalization;
using System.Text.Json;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Modules.Reporting.Contracts.Export;
using Endatix.Modules.Reporting.Features.Export.Integrations.Crunch.Shoji;
using Endatix.Modules.Reporting.Features.Export.Tabular;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Features.Export;

internal sealed class SavedExportNameChecks(IExportFormatRepository formats, DraftExportSchema schemas, IColumnAliasTransformerRegistry aliases)
{
    public async Task<IReadOnlyList<FormCheckFinding>> ForFormAsync(FormCheckInput input, CancellationToken ct)
    {
        var available = (await formats.ListAsync(input.TenantId, ct)).Where(IsChecked).ToList();
        if (available.Count == 0)
        {
            return [];
        }
        return await InspectAsync(input, available, ct);
    }

    private async Task<IReadOnlyList<FormCheckFinding>> InspectAsync(FormCheckInput input, List<ExportFormatDto> available, CancellationToken ct)
    {
        try
        {
            var schema = await schemas.ReadAsync(input, ct);
            return [.. available.SelectMany(format => ForFormat(schema, format))];
        }
        catch (SchemaCompilationLimitExceededException limit)
        {
            var warning = limit.LimitKind is SchemaCompilationLimitKind.MaxQuestions or SchemaCompilationLimitKind.MaxColumns;
            return [Incomplete(limit.LimitKind.ToString(), "Reduce the affected choices, rows or nested elements and check again.", warning)];
        }
        catch (Exception ex) when (ex is ReportingSchemaAliasConflictException or DuplicatePanelValueNameException)
        {
            return [ex is DuplicatePanelValueNameException
                ? Incomplete("DuplicatePanelValueName", "Give each driven panel a distinct value name and check again.")
                : Incomplete(ReportingSchemaAliasConflictException.CODE, "Review the draft's question and choice names against the retained reporting schema.")];
        }
    }

    private static FormCheckFinding Incomplete(string reason, string recovery, bool warning = false) => new(
        $"export/check-incomplete:{reason}", "export/check-incomplete", warning ? "warning" : "error", !warning, warning,
        $"Saved export names could not be checked because the reporting schema could not be compiled ({reason}). {recovery}", new(),
        JsonSerializer.SerializeToElement(new { reason }));

    private static bool IsChecked(ExportFormatDto format) =>
        TabularExportDataSource.Capabilities.Concat(ShojiCodebookExportDataSource.Capabilities)
            .Any(capability => capability.WireKey == format.WireKey);

    internal IEnumerable<FormCheckFinding> ForFormat(FormSchemaEntity schema, ExportFormatDto format)
    {
        var settings = format.Settings;
        if (format.ExportTarget == ExportTarget.Codebook)
        {
            settings = settings with { Locale = ReportingExportSchemaHelper.ResolveLocaleOrDefault(settings.Locale) };
        }
        if (!ReportingExportSchemaHelper.IsLocaleAllowed(schema.Locales, settings.Locale))
        {
            return [];
        }
        var request = ExportNameRequest.ForDownload(schema, (format.WireKey, settings), aliases);
        return ExportNameCollisions.Find(request).Select(c => Finding(format, c));
    }

    private static FormCheckFinding Finding(ExportFormatDto format, ExportNameCollision collision)
    {
        var formatId = format.Id.ToString(CultureInfo.InvariantCulture);
        var profile = ColumnAliasProfileWire.ToWireValue(collision.Profile);
        var key = $"{PublicationExportNameCheck.COLLISION}:{formatId}/{profile}/{Uri.EscapeDataString(collision.Separator)}/{Uri.EscapeDataString(collision.Name)}";
        return new(key, PublicationExportNameCheck.COLLISION, "warning", false, true,
            $"{format.Name}: {collision.Error().ErrorMessage}", new(), JsonSerializer.SerializeToElement(new
            {
                formatId,
                format = format.Name,
                name = collision.Name,
                first = Meaning(collision.First),
                second = Meaning(collision.Second),
                profile,
                separator = collision.Separator
            }))
        { Group = ExportFindingGroups.ForQuestion(collision.Rename, format.Name) };
    }

    private static object Meaning(ExportNameMeaning meaning) =>
        new { question = meaning.Question, kind = meaning.Kind.ToString().ToLowerInvariant(), column = meaning.Column };
}
