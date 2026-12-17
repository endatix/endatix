using System.Text.Json;
using Endatix.Core.Versioning;

namespace Endatix.Core.UseCases.FormDrafts;

internal sealed class SurveyCheckShape
{
    private const string CODE = "definition/invalid-shape";
    private const string ROOT_MESSAGE = "Use a survey object at the root of the document.";
    private static readonly string[] _containers = ["pages", "elements", "templateElements", "calculatedValues"];

    // Keyed by the comparison address: JsonElement has no identity hash, so keying by node is quadratic.
    private readonly Dictionary<string, string> _replacements = new(StringComparer.Ordinal);
    private CancellationToken _cancellationToken;
    internal List<FormCheckFinding> Findings { get; } = [];

    /// <summary>The finding for a stored survey the parser refuses.</summary>
    internal static FormCheckFinding Unreadable => Finding(new(), "", ROOT_MESSAGE);

    internal JsonElement Inspect(JsonElement definition, CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;
        if (definition.ValueKind != JsonValueKind.Object)
        {
            Reject(new(), "", ROOT_MESSAGE, "{}");
        }
        else
        {
            InspectContainer(definition, "", new());
        }
        return _replacements.Count == 0 ? definition : Project(definition);
    }

    private void InspectContainer(JsonElement container, string address, FindingPath location)
    {
        var effective = EffectiveContainers(container);
        var index = 0;
        foreach (var property in container.EnumerateObject())
        {
            if (!effective.Contains(index++))
            {
                continue;
            }
            var path = SurveyDiff.Child(address, property.Name);
            if (property.Value.ValueKind != JsonValueKind.Array)
            {
                Reject(location with { Property = property.Name }, path, $"Use an array for '{property.Name}'.", "[]");
                continue;
            }
            InspectMembers(property, path, location);
        }
    }

    // SurveyJS, like TryGetProperty, reads the last of repeated property names; an earlier one has no effect.
    private static HashSet<int> EffectiveContainers(JsonElement container)
    {
        var last = new Dictionary<string, int>(StringComparer.Ordinal);
        var index = 0;
        foreach (var property in container.EnumerateObject())
        {
            if (_containers.Contains(property.Name))
            {
                last[property.Name] = index;
            }
            index++;
        }
        return [.. last.Values];
    }

    private void InspectMembers(JsonProperty property, string path, FindingPath parent)
    {
        foreach (var (node, address) in SurveyArrayIdentity.Members(property.Value, property.Name, path))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var location = property.Name == "pages" ? new FindingPath(Page: address) : parent with { Element = address };
            if (node.ValueKind == JsonValueKind.Object)
            {
                InspectContainer(node, address, location);
                continue;
            }
            // Keep indices intact for sibling findings. An inert element contributes no keys.
            var replacement = property.Name is "elements" or "templateElements" ? """{"type":"html"}""" : "{}";
            Reject(location, address, $"Use an object for this entry in '{property.Name}'.", replacement);
        }
    }

    private void Reject(FindingPath location, string address, string message, string replacement)
    {
        Findings.Add(Finding(location, address, message));
        _replacements[address] = replacement;
    }

    private static FormCheckFinding Finding(FindingPath location, string address, string message) =>
        new($"{CODE}:{address}", CODE, "error", true, false, message, location);

    // Only a malformed document takes this path. The returned projection is used solely
    // for checking unaffected siblings; the version, hash and stored document stay original.
    private JsonElement Project(JsonElement definition)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            if (!TryReplace(writer, ""))
            {
                WriteContainer(writer, definition, "");
            }
        }
        return JsonSerializer.Deserialize<JsonElement>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    private void WriteContainer(Utf8JsonWriter writer, JsonElement container, string address)
    {
        var effective = EffectiveContainers(container);
        var index = 0;
        writer.WriteStartObject();
        foreach (var property in container.EnumerateObject())
        {
            writer.WritePropertyName(property.Name);
            if (!effective.Contains(index++))
            {
                property.Value.WriteTo(writer);
                continue;
            }
            var path = SurveyDiff.Child(address, property.Name);
            if (!TryReplace(writer, path))
            {
                WriteMembers(writer, property, path);
            }
        }
        writer.WriteEndObject();
    }

    // Inspect replaced every member that is not an object, so each one left is a container.
    private void WriteMembers(Utf8JsonWriter writer, JsonProperty property, string path)
    {
        writer.WriteStartArray();
        foreach (var (node, address) in SurveyArrayIdentity.Members(property.Value, property.Name, path))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (!TryReplace(writer, address))
            {
                WriteContainer(writer, node, address);
            }
        }
        writer.WriteEndArray();
    }

    private bool TryReplace(Utf8JsonWriter writer, string address)
    {
        if (!_replacements.TryGetValue(address, out var replacement))
        {
            return false;
        }
        writer.WriteRawValue(replacement);
        return true;
    }
}
