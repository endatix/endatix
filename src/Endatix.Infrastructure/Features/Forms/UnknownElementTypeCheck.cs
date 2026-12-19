using System.Collections.Frozen;
using System.Text.Json;
using Ardalis.Specification;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Infrastructure.Features.Forms;

/// <summary>Warns about element types neither survey-core, the Hub nor the tenant's custom questions define.</summary>
/// <remarks>A warning, not a blocker: the Hub registers further question types in code (P2b adds a seam for them).</remarks>
internal sealed class UnknownElementTypeCheck(IRepository<CustomQuestion> questions) : IFormDefinitionCheck
{
    public string Code => "element/unknown-type";
    public FormCheckStage Stage => FormCheckStage.Draft;

    // Creatable survey-core question and panel classes, plus the Hub's registered classes.
    private static readonly FrozenSet<string> _builtIns = new[]
    {
        "panel", "page", "expression", "matrixdropdownbase", "matrixdropdown", "matrixdynamic", "dropdown",
        "matrix", "textbase", "text", "multipletext", "flowpanel", "nonvalue", "empty", "checkbox", "tagbox",
        "ranking", "comment", "file", "html", "radiogroup", "rating", "slider", "boolean", "imagepicker",
        "imagemap", "image", "signaturepad", "paneldynamic", "buttongroup", "richtexteditor", "audiorecorder",
        "dragcategorize"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<FormCheckFinding>> RunAsync(FormCheckInput input, CancellationToken cancellationToken)
    {
        var candidates = LocatedSurveyElement.In(input.Definition).Where(element =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return !_builtIns.Contains(Text(element.Node, "type") ?? "");
        }).ToArray();
        if (candidates.Length == 0)
        {
            return [];
        }
        var definitions = await questions.ListAsync(new ComponentDefinitions(input.TenantId), cancellationToken);
        var names = definitions.Select(ComponentName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return candidates.Where(e => !names.Contains(Text(e.Node, "type") ?? "")).Select(e => new FormCheckFinding(
            $"{Code}:{e.Path.Element}/type", Code, "warning", false, true,
            Message(Text(e.Node, "type")), e.Path with { Property = "type" })).ToArray();
    }

    // A missing, empty or non-string type names nothing, so say that instead of quoting an empty name.
    private static string Message(string? type) =>
        string.IsNullOrWhiteSpace(type) ? "Element has no question type." : $"Unknown element type '{type}'.";

    // A stored custom question the parser refuses defines no type; the check only warns, so it must not fail.
    private static string? ComponentName(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var definition = document.RootElement;
            return string.IsNullOrWhiteSpace(Text(definition, "title")) ? null : Text(definition, "name")?.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement node, string property) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private sealed class ComponentDefinitions : Specification<CustomQuestion, string>
    {
        internal ComponentDefinitions(long tenantId) => Query.Where(q => q.TenantId == tenantId).Select(q => q.JsonData);
    }
}
