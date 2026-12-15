using System.Text.Json;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Modules.Reporting.Shared.SurveyJs;

namespace Endatix.Modules.Reporting.Features.Export;

internal static class ExportFindingGroups
{
    internal static FindingGroup ForQuestion(string question, string format) =>
        new(Key(question), $"Question '{question}' has an export-name clash", [format]);

    private static string Key(string question) => $"export/question:{Uri.EscapeDataString(question)}";

    internal static IReadOnlyList<FormCheckFinding> WithLocations(JsonElement definition, List<FormCheckFinding> findings)
    {
        var groups = findings.Where(f => f.Group is not null).Select(f => f.Group!).GroupBy(g => g.Key)
            .ToDictionary(g => g.Key, g => g.First() with
            {
                Affects = g.SelectMany(item => item.Affects).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
            });
        if (groups.Count == 0)
        {
            return findings;
        }
        var locations = Locations(definition, groups);
        return findings.Select(f => f.Group is { } group ? f with
        {
            Group = groups[group.Key],
            Path = locations.GetValueOrDefault(group.Key) ?? f.Path
        } : f).ToArray();
    }

    private static Dictionary<string, FindingPath?> Locations(JsonElement definition, Dictionary<string, FindingGroup> groups)
    {
        var paths = new Dictionary<string, FindingPath?>();
        foreach (var item in LocatedSurveyElement.In(definition))
        {
            if (item.Node.GetStringProperty("name") is not { } name)
            {
                continue;
            }
            var key = Key(name);
            if (groups.ContainsKey(key) && !paths.TryAdd(key, item.Path))
            {
                paths[key] = null; // A duplicate name cannot identify one navigation target.
            }
        }
        return paths;
    }
}
