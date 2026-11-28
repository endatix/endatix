using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Modules.Reporting.Shared.SurveyJs;

namespace Endatix.Modules.Reporting.Features.Export;

internal sealed class PublicationExportNameCheck(SavedExportNameChecks? saved = null) : IFormDefinitionCheck
{
    private static readonly string[] _legacyFormats = ["csv", "csv-shoji"];
    internal const string COLLISION = "export/name-collision";
    public string Code => COLLISION;
    public FormCheckStage Stage => FormCheckStage.Publication;

    public async Task<IReadOnlyList<FormCheckFinding>> RunAsync(FormCheckInput input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var findings = LegacyFindings(input.Definition).ToList();
        if (saved is not null)
        {
            findings.AddRange(await saved.ForFormAsync(input, cancellationToken));
        }
        return findings;
    }

    // The default SQL exporters read page elements, descending through static panels only.
    // Their first AnswersModel supplies the actual headers; a draft only identifies possible matches.
    private static IEnumerable<FormCheckFinding> LegacyFindings(JsonElement definition)
    {
        var names = Children(definition, "pages").SelectMany(LegacyAnswerKeys).Where(SubmissionExportRow.SystemColumns.Contains)
            .Distinct(StringComparer.Ordinal);
        return names.SelectMany(name => _legacyFormats.Select(format =>
            new FormCheckFinding($"{COLLISION}:legacy/{format}/{name}", COLLISION, "warning", false, true,
                $"Built-in {format}: if the first exported row contains answer '{name}', it repeats the fixed '{name}' header.",
                new(), JsonSerializer.SerializeToElement(new { format, name, possible = true }))));
    }

    private static IEnumerable<string> LegacyAnswerKeys(JsonElement container) =>
        Children(container, "elements").SelectMany(AnswerKeys);

    private static IEnumerable<string> AnswerKeys(JsonElement node)
    {
        if (node.GetStringProperty("type") == "panel")
        {
            return LegacyAnswerKeys(node);
        }
        return node.GetStringProperty("name") is { } name ? [name] : [];
    }

    private static IEnumerable<JsonElement> Children(JsonElement container, string property) =>
        container.TryGetArrayProperty(property, out var array) ? array.EnumerateArray() : Enumerable.Empty<JsonElement>();
}
