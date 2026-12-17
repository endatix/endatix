namespace Endatix.Core.Versioning;

/// <summary>Bounds the work of one comparison. Past either limit the comparison stops building changes.</summary>
internal sealed record SurveyDiffBudget(int MaxChanges, long MaxPathCharacters)
{
    // The largest production survey (1.0 MB, 1,477 pages) has 20,447 leaf values and 930,659 path characters
    // if every leaf changed; these limits leave about 2.4 and 4.3 times that.
    internal const int MAX_CHANGES = 50_000;
    internal const long MAX_PATH_CHARACTERS = 4_000_000;

    internal static SurveyDiffBudget Default { get; } = new(MAX_CHANGES, MAX_PATH_CHARACTERS);
}
