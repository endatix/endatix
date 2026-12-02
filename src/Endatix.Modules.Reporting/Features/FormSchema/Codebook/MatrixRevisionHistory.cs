using System.Text.Json;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Endatix.Modules.Reporting.Shared.SurveyJs;

namespace Endatix.Modules.Reporting.Features.FormSchema.Codebook;

/// <summary>
/// Raised during a merge compile when a stored unmarked radio-matrix book cannot be proven: the writer before
/// typed matrix codes stored only a label and an ordinal, so the typed code behind each stored ID is unknown.
/// The processor retries once with the form's revision history; if that cannot prove every ID either, the
/// previous reporting schema is kept (409). It never guesses the codes from today's definition.
/// </summary>
internal sealed class MatrixHistoryRequiredException(string question) : ReportingSchemaAliasConflictException(
    $"The stored category identities of matrix '{question}' need a matching historical definition. The previous reporting schema was retained.");

internal sealed record CodebookSource(string? Json, MatrixRevisionHistory? History = null);

/// <summary>
/// One past revision of a radio matrix, written twice: <see cref="Published"/> holds the columns the writer
/// before typed matrix codes stored (label and ordinal only), <see cref="Typed"/> the typed columns behind those
/// same IDs. Used when a stored unmarked book is proven from the revision history, never from today's definition.
/// </summary>
internal sealed record UnmarkedColumnsReplay(JsonElement Published, JsonElement Typed)
{
    internal bool IsPrefixOf(UnmarkedColumnsReplay whole) =>
        IsPrefix(Published, whole.Published) && IsPrefix(Typed, whole.Typed);

    private static bool IsPrefix(JsonElement part, JsonElement whole) =>
        part.GetArrayLength() <= whole.GetArrayLength() &&
        part.EnumerateArray().Zip(whole.EnumerateArray()).All(pair => JsonElement.DeepEquals(pair.First, pair.Second));
}

/// <summary>
/// Proves the typed codes behind a stored unmarked radio-matrix book by replaying the form's stored revisions in
/// order. It runs only on a merge retry, when a stored book has no typed matrix codes and the current definition
/// has numeric columns. The writer before typed matrix codes stored only a label and an ordinal, so the typed code
/// behind each stored ID is unknown. Throws <see cref="MatrixHistoryRequiredException"/> when the revisions do not
/// prove every ID; it never guesses the codes from today's definition.
/// </summary>
internal sealed class MatrixRevisionHistory(MergedFormSchema storedMap, IReadOnlyList<string> definitions)
{
    internal JsonElement ProveTypedColumns(string name, JsonElement stored)
    {
        var matrices = MatrixRevisions(name);
        return TryProveFromOneRevision(name, stored, matrices) ?? ProveMergedStringColumns(name, stored, matrices);
    }

    // The stored book equals what one revision published, and every revision before it is a prefix of it.
    // Returns null when that does not hold.
    private JsonElement? TryProveFromOneRevision(string name, JsonElement stored, List<JsonElement> matrices)
    {
        var values = stored.EnumerateArray().Select(column => column.GetProperty(SurveyJsPropertyNames.Value).GetString()!).ToList();
        if (!StoredRowsMatch(name, values))
        {
            return null;
        }

        var replays = matrices.Select(FormSchemaCodebookBuilder.ReplayUnmarkedColumns).ToList();
        var whole = replays.Find(replay => JsonElement.DeepEquals(replay.Published, stored));
        return whole is not null && replays.TrueForAll(replay => replay.IsPrefixOf(whole)) ? whole.Typed : null;
    }

    // Revisions before the matrix existed are skipped: they published no matrix IDs. From the revision that
    // introduced it on, every revision must define it, so a gap refuses even when a later revision matches the
    // stored book. An unreadable revision, or one where another question uses the name, always refuses.
    private List<JsonElement> MatrixRevisions(string name) =>
        [.. definitions.Select(definition => FormSchemaCodebookBuilder.HistoricalRadio(definition, name))
            .SkipWhile(matrix => matrix is null)
            .Select(matrix => matrix ?? throw new MatrixHistoryRequiredException(name))];

    // An unmarked string book merged from several revisions may match no single revision. Replaying every revision
    // in order, by ID rather than display order, must reproduce it exactly.
    private JsonElement ProveMergedStringColumns(string name, JsonElement stored, List<JsonElement> matrices)
    {
        if (matrices.Count < 2)
        {
            throw new MatrixHistoryRequiredException(name);
        }

        var values = stored.EnumerateArray().OrderBy(column => column.GetProperty(FormSchemaCodebookPropertyNames.Id).GetInt32())
            .Select(column => column.GetProperty(SurveyJsPropertyNames.Value).GetString()!).ToList();
        var replay = matrices.Select(matrix => FormSchemaCodebookBuilder.HistoricalStringMatrix(matrix, name))
            .Aggregate((prior, next) => new PublishedMatrixCategories(name).Merge(prior, next, history: null));
        if (!StoredRowsMatch(name, values) || !JsonElement.DeepEquals(stored, replay.GetProperty(SurveyJsPropertyNames.Columns)))
        {
            throw new MatrixHistoryRequiredException(name);
        }

        return stored;
    }

    private bool StoredRowsMatch(string name, List<string> values)
    {
        var rows = storedMap.Columns.Where(column => column.Kind == FormSchemaColumnKind.MatrixRow && column.SourceQuestion == name).ToList();
        return values.Distinct(StringComparer.Ordinal).Count() == values.Count && rows.Count > 0 &&
            rows.All(row => row.MatrixColumnChoices is { } codes && codes.SequenceEqual(values, StringComparer.Ordinal));
    }
}
