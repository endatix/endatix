using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Modules.Reporting.Shared.SurveyJs;

namespace Endatix.Modules.Reporting.Features.Export;

internal sealed class PublicationExportNameCheck(SavedExportNameChecks? saved = null) : IFormDefinitionCheck
{
    private static readonly string[] _legacyFormats = ["csv", "csv-shoji", "json", "xlsx"];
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
        var located = ExportFindingGroups.WithLocations(input.Definition, findings);
        foreach (var finding in located)
        {
            if (finding.ReviewDetails is { } details)
            {
                FindingReviewDetails.RecordProducerDetails(finding, details);
            }
        }
        return located;
    }

    // The default SQL exporters read page elements, descending through static panels only.
    // Their first AnswersModel supplies the actual headers; a draft only identifies possible matches.
    private static IEnumerable<FormCheckFinding> LegacyFindings(JsonElement definition)
    {
        var answers = Children(definition, "pages").SelectMany(LegacyAnswerKeys).Distinct(StringComparer.Ordinal).ToList();
        return _legacyFormats.SelectMany(format => PossibleDuplicates(format, answers));
    }

    private static IEnumerable<FormCheckFinding> PossibleDuplicates(string format, List<string> answers)
    {
        var headers = SubmissionExportRow.SystemColumns.OrderedKeys.Select(key => ExportNameRequest.WrittenName(format, key))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var answer in answers)
        {
            var name = ExportNameRequest.WrittenName(format, answer);
            if (headers.Contains(name))
            {
                var data = JsonSerializer.SerializeToElement(new { format, name, answer, possible = true });
                yield return new($"{COLLISION}:legacy/{format}/{answer}", COLLISION, "warning", false, true,
                    $"Built-in {format}: if the first exported row contains answer '{answer}', the fixed name '{name}' appears twice.",
                    new(), data)
                {
                    Group = ExportFindingGroups.ForQuestion(answer, $"{format} (built-in)"),
                    ReviewDetails = new(data, [JsonSerializer.SerializeToElement(new { kind = "built-in", format })])
                };
            }
        }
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
