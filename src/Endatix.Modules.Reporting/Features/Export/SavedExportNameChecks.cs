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
            var finding = Incomplete(limit.LimitKind.ToString(), "Reduce the affected choices, rows or nested elements and check again.", warning);
            return [finding with { ReviewDetails = warning ? IncompleteReview(limit, available) : null }];
        }
        catch (Exception ex) when (ex is ReportingSchemaAliasConflictException or DuplicatePanelValueNameException)
        {
            return [ex is DuplicatePanelValueNameException
                ? Incomplete("DuplicatePanelValueName", "Give each driven panel a distinct value name and check again.")
                : Incomplete(ReportingSchemaAliasConflictException.CODE, "Review the draft's question and choice names against the retained reporting schema.")];
        }
    }

    private static FindingReviewDetails IncompleteReview(SchemaCompilationLimitExceededException limit, List<ExportFormatDto> available) =>
        new(JsonSerializer.SerializeToElement(new { reason = limit.LimitKind.ToString(), limit.Limit, limit.Actual, limit.Context }),
            available.Select(format =>
                FormatIdentity(format, ExportNameRequest.EffectiveSettings(format.WireKey, CheckSettings(format)))).ToArray());

    private static FormCheckFinding Incomplete(string reason, string recovery, bool warning = false) => new(
        $"export/check-incomplete:{reason}", "export/check-incomplete", warning ? "warning" : "error", !warning, warning,
        $"Saved export names could not be checked because the reporting schema could not be compiled ({reason}). {recovery}", new(),
        JsonSerializer.SerializeToElement(new { reason }));

    private static bool IsChecked(ExportFormatDto format) =>
        TabularExportDataSource.Capabilities.Concat(ShojiCodebookExportDataSource.Capabilities)
            .Any(capability => capability.WireKey == format.WireKey);

    internal IEnumerable<FormCheckFinding> ForFormat(FormSchemaEntity schema, ExportFormatDto format)
    {
        var request = ExportNameRequest.ForDownload(schema, (format.WireKey, CheckSettings(format)), aliases);
        if (!ReportingExportSchemaHelper.IsLocaleAllowed(schema.Locales, request.Settings.Locale))
        {
            return [];
        }
        return ExportNameCollisions.Find(request).Select(c => Finding(format, request.Settings, c));
    }

    private static ExportFormatSettings CheckSettings(ExportFormatDto format) => format.ExportTarget == ExportTarget.Codebook
        ? format.Settings with { Locale = ReportingExportSchemaHelper.ResolveLocaleOrDefault(format.Settings.Locale) }
        : format.Settings;

    private static FormCheckFinding Finding(ExportFormatDto format, ExportFormatSettings settings, ExportNameCollision collision)
    {
        var formatId = format.Id.ToString(CultureInfo.InvariantCulture);
        var profile = ColumnAliasProfileWire.ToWireValue(collision.Profile);
        var key = $"{PublicationExportNameCheck.COLLISION}:{formatId}/{profile}/{Uri.EscapeDataString(collision.Separator)}/{Uri.EscapeDataString(collision.Name)}";
        return new(key, PublicationExportNameCheck.COLLISION, "warning", false, true,
            $"{format.Name}: {collision.Error().ErrorMessage}", new(), CollisionData(format, collision))
        {
            Group = ExportFindingGroups.ForQuestion(collision.Rename, format.Name),
            ReviewDetails = CollisionReview(collision, FormatIdentity(format, settings))
        };
    }

    private static JsonElement CollisionData(ExportFormatDto format, ExportNameCollision collision) =>
        JsonSerializer.SerializeToElement(new
        {
            formatId = format.Id.ToString(CultureInfo.InvariantCulture),
            format = format.Name,
            name = collision.Name,
            first = Meaning(collision.First),
            second = Meaning(collision.Second),
            profile = ColumnAliasProfileWire.ToWireValue(collision.Profile),
            separator = collision.Separator
        });

    private static FindingReviewDetails CollisionReview(ExportNameCollision collision, JsonElement format)
    {
        // A collision is the same regardless of which competing owner the planner sees first.
        var owners = new[] { collision.First, collision.Second }.Select(meaning => JsonSerializer.Serialize(Meaning(meaning)))
            .Order(StringComparer.Ordinal).ToArray();
        return new(JsonSerializer.SerializeToElement(new { collision.Name, collision.Profile, collision.Separator, owners }), [format]);
    }

    private static JsonElement FormatIdentity(ExportFormatDto format, ExportFormatSettings settings) =>
        JsonSerializer.SerializeToElement(new
        {
            kind = "saved",
            format.Id,
            format.WireKey,
            settings = settings with { ColumnScope = settings.ColumnScope?.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() }
        });

    private static object Meaning(ExportNameMeaning meaning) =>
        new { question = meaning.Question, kind = meaning.Kind.ToString().ToLowerInvariant(), column = meaning.Column };
}
