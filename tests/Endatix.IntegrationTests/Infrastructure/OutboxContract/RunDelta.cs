using System.Text.RegularExpressions;

namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

/// <summary>
/// What a run changed, row by row and call by call, with the ids, keys and hashes each run makes for itself masked,
/// so two runs on different data compare by what they did.
/// </summary>
internal static partial class RunDelta
{
    public static IReadOnlyList<string> Of(JobRun run) =>
        [.. run.Before!.DeltaTo(run.After!).Select(Masked).Order(StringComparer.Ordinal)];

    /// <summary>The changes in <paramref name="expected"/> that <paramref name="actual"/> lacks, and the ones it adds.</summary>
    public static (IReadOnlyList<string> Missing, IReadOnlyList<string> Extra) Compare(IReadOnlyList<string> expected, IReadOnlyList<string> actual) =>
        (Without(expected, actual), Without(actual, expected));

    // Each entry counts as often as it occurs: a run that writes the same row once is not one that writes it twice.
    internal static IReadOnlyList<string> Without(IEnumerable<string> rows, IEnumerable<string> removed)
    {
        var left = removed.GroupBy(row => row, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        List<string> kept = [];
        foreach (var row in rows)
        {
            if (left.TryGetValue(row, out var count) && count > 0)
            {
                left[row] = count - 1;
            }
            else
            {
                kept.Add(row);
            }
        }

        return kept;
    }

    internal static string Masked(string change) =>
        LongNumber().Replace(LongHex().Replace(DashedGuid().Replace(change, "guid"), "hex"), "id");

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.None, 1000)]
    private static partial Regex DashedGuid();

    [GeneratedRegex("[0-9a-fA-F]{32,}", RegexOptions.None, 1000)]
    private static partial Regex LongHex();

    [GeneratedRegex("(?<![0-9A-Za-z])[0-9]{10,}(?![0-9A-Za-z])", RegexOptions.None, 1000)]
    private static partial Regex LongNumber();
}
