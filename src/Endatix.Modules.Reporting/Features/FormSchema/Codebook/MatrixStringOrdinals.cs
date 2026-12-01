using System.Text.Json;
using System.Text.Json.Nodes;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Endatix.Modules.Reporting.Shared.SurveyJs;

namespace Endatix.Modules.Reporting.Features.FormSchema.Codebook;

/// <summary>A merged flattening map and the codebook it agrees with.</summary>
internal sealed record MatrixOrdinalSchema(MergedFormSchema Map, string Codebook);

internal static class MatrixStringOrdinals
{
    // A string-only matrix uses its published category ids in every row, including rows added after a reorder.
    // Empty historical maps store literal answers. Mixed matrices also have raw numeric codes, not just ordinals.
    internal static MatrixOrdinalSchema Apply(MergedFormSchema merged, string codebook, MergedFormSchema? previous)
    {
        var sources = previous is null
            ? []
            : merged.Columns.Where(UsesOrdinalMap).Select(row => row.SourceQuestion).ToHashSet(StringComparer.Ordinal);
        if (sources.Count == 0)
        {
            return new(merged, codebook);
        }

        var (ordinals, rebuilt) = StringOrdinals(codebook, sources, previous!);
        return new(new(merged.Columns.Select(row => ApplyToRow(row, ordinals))), Rewrite(codebook, rebuilt));
    }

    // Each string-only matrix's ordinals, and the columns of every book rebuilt from its stored rows.
    private static (Dictionary<string, string[]> Ordinals, Dictionary<string, JsonArray> Rebuilt) StringOrdinals(
        string codebook, HashSet<string?> sources, MergedFormSchema previous)
    {
        Dictionary<string, JsonArray> rebuilt = new(StringComparer.Ordinal);
        using var book = JsonDocument.Parse(codebook);
        var ordinals = book.RootElement.GetProperty(FormSchemaCodebookPropertyNames.Questions).EnumerateObject()
            .Where(q => sources.Contains(q.Name) && HasStringOrdinals(q.Value))
            .ToDictionary(q => q.Name, q => Ordinals(q, Published(previous, q.Name), rebuilt), StringComparer.Ordinal);
        return (ordinals, rebuilt);
    }

    private static bool UsesOrdinalMap(FormSchemaColumn row) =>
        row.Kind == FormSchemaColumnKind.MatrixRow && row.MatrixColumnChoices is { Count: > 0 };

    private static bool HasStringOrdinals(JsonElement question) =>
        FormSchemaCodebookExportShape.OfQuestionEntry(question) == FormSchemaCodebookExportShape.CategoricalArray.Name &&
        question.TryGetColumns(out var columns) && !columns.EnumerateArray().Any(MatrixCode.IsNumericColumn);

    private static List<IReadOnlyList<string>> Published(MergedFormSchema previous, string question) =>
        [.. previous.Columns.Where(row => UsesOrdinalMap(row) && row.SourceQuestion == question).Select(row => row.MatrixColumnChoices!)];

    // The book's order, when every stored row agrees with it. An unmarked (0.9.3) book that published IDs other than
    // the ordinals its rows carry is rebuilt from those rows, so the stored data keeps its meaning.
    private static string[] Ordinals(JsonProperty question, List<IReadOnlyList<string>> published, Dictionary<string, JsonArray> rebuilt)
    {
        var values = OrderedValues(question);
        if (published.TrueForAll(p => IsPrefix(p, values)))
        {
            return values;
        }

        var longest = published.MaxBy(p => p.Count)!;
        if (question.Value.GetBooleanProperty(FormSchemaCodebookPropertyNames.TYPED_MATRIX_CODES) ||
            longest.Distinct(StringComparer.Ordinal).Count() != longest.Count || !published.TrueForAll(p => IsPrefix(p, longest)))
        {
            throw new PublishedMatrixCategories(question.Name).Conflict();
        }

        string[] order = [.. longest, .. values.Where(v => !longest.Contains(v, StringComparer.Ordinal))];
        rebuilt[question.Name] = Columns(question.Value, order);
        return order;
    }

    private static bool IsPrefix(IReadOnlyList<string> part, IReadOnlyList<string> whole) =>
        part.Count <= whole.Count && whole.Take(part.Count).SequenceEqual(part, StringComparer.Ordinal);

    private static string[] OrderedValues(JsonProperty question)
    {
        var columns = question.Value.GetProperty(SurveyJsPropertyNames.Columns).EnumerateArray()
            .OrderBy(c => c.GetProperty(FormSchemaCodebookPropertyNames.Id).GetInt32());
        List<string> values = [];
        foreach (var column in columns)
        {
            if (column.GetProperty(FormSchemaCodebookPropertyNames.Id).GetInt32() != values.Count + 1)
            {
                throw new PublishedMatrixCategories(question.Name).Conflict();
            }

            values.Add(column.GetProperty(SurveyJsPropertyNames.Value).GetString()!);
        }

        return [.. values];
    }

    // A value the stored rows carry that the book no longer lists was removed before 0.9.3 dropped it; only its value
    // survives, so it is labeled with it. Entries keep the builder's order (the book's, then removed values), so a
    // later legacy replay compares the same array whether or not a string-only merge ran in between.
    private static JsonArray Columns(JsonElement question, string[] order)
    {
        var ids = order.Select((value, i) => (value, i)).ToDictionary(p => p.value, p => p.i + 1, StringComparer.Ordinal);
        var known = question.GetProperty(SurveyJsPropertyNames.Columns).EnumerateArray()
            .Select(c => JsonNode.Parse(c.GetRawText())!).ToList();
        var listed = known.Select(c => (string)c[SurveyJsPropertyNames.Value]!).ToHashSet(StringComparer.Ordinal);
        var restored = order.Where(v => !listed.Contains(v)).Select(v => (JsonNode)new JsonObject
        {
            [SurveyJsPropertyNames.Value] = v,
            [SurveyJsPropertyNames.Text] = new JsonObject { [SurveyJsPropertyNames.DefaultLocale] = v },
        });
        JsonArray columns = [];
        foreach (var entry in known.Concat(restored))
        {
            entry[FormSchemaCodebookPropertyNames.Id] = ids[(string)entry[SurveyJsPropertyNames.Value]!];
            columns.Add(entry);
        }

        return columns;
    }

    private static string Rewrite(string codebook, Dictionary<string, JsonArray> rebuilt)
    {
        if (rebuilt.Count == 0)
        {
            return codebook;
        }

        var book = JsonNode.Parse(codebook)!;
        var questions = book[FormSchemaCodebookPropertyNames.Questions]!;
        foreach (var (name, columns) in rebuilt)
        {
            questions[name]![SurveyJsPropertyNames.Columns] = columns;
        }

        return book.ToJsonString();
    }

    private static FormSchemaColumn ApplyToRow(FormSchemaColumn row, Dictionary<string, string[]> ordinals) =>
        UsesOrdinalMap(row) && row.SourceQuestion is { } name && ordinals.TryGetValue(name, out var choices)
            ? row with { MatrixColumnChoices = choices }
            : row;
}
