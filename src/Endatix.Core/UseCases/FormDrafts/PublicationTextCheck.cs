using System.Text.Json;

namespace Endatix.Core.UseCases.FormDrafts;

internal static class PublicationTextCheck
{
    internal static void Inspect(JsonElement document, List<FormCheckFinding> findings)
    {
        if (ContainsNul(document))
        {
            findings.Add(Finding);
        }
    }

    private static bool ContainsNul(JsonElement node) => node.ValueKind switch
    {
        JsonValueKind.Object => node.EnumerateObject().Any(p => p.Name.Contains('\0') || ContainsNul(p.Value)),
        JsonValueKind.Array => node.EnumerateArray().Any(ContainsNul),
        JsonValueKind.String => node.GetString()!.Contains('\0'),
        _ => false
    };

    private static FormCheckFinding Finding => new("definition/nul-character:", "definition/nul-character",
        "error", true, false, "Remove the null character (U+0000) from survey keys and text before publishing.", new());
}
