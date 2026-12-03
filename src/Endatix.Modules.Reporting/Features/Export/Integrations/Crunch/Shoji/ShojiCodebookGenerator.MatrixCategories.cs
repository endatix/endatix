using System.Text.Json;
using Endatix.Modules.Reporting.Features.FormSchema.Codebook;
using Endatix.Modules.Reporting.Shared.SurveyJs;

namespace Endatix.Modules.Reporting.Features.Export.Integrations.Crunch.Shoji;

internal static partial class ShojiCodebookGenerator
{
    private sealed record MatrixCategory(int Id, string Label, string Value);

    private static void WriteMatrixCategories(Utf8JsonWriter writer, JsonElement question)
    {
        if (!question.TryGetColumns(out var columns))
        {
            WriteCategories(writer, []);
            return;
        }

        var categories = columns.EnumerateArray()
            .Where(c => c.TryGetPropertyValue(FormSchemaCodebookPropertyNames.Id) is { ValueKind: JsonValueKind.Number })
            .Select(MatrixNameSource).ToList();
        var names = DistinctNameRule(question, columns) is { } isDistinct ? PublishedNames(categories, isDistinct) : null;
        WriteCategories(writer, [.. categories.Select(c => (names?[c.Id] ?? c.Label, c.Id, c.Id))]);
    }

    private static MatrixCategory MatrixNameSource(JsonElement column)
    {
        var source = column.TryGetPropertyValue(FormSchemaCodebookPropertyNames.PUBLISHED_NAME_SOURCE) ?? column;
        return new(column.GetProperty(FormSchemaCodebookPropertyNames.Id).GetInt32(),
            ReadDefaultLocalizedText(source, ShojiCodebookPropertyNames.Text).Trim(),
            source.GetStringProperty(SurveyJsPropertyNames.Value) ?? string.Empty);
    }

    // Which categories need a name of their own; null keeps every label as written.
    private static Func<MatrixCategory, bool>? DistinctNameRule(JsonElement question, JsonElement columns)
    {
        if (columns.EnumerateArray().Any(MatrixCode.IsNumericColumn))
        {
            return _ => true;
        }

        return question.GetBooleanProperty(FormSchemaCodebookPropertyNames.TYPED_MATRIX_CODES)
            ? c => c.Value != c.Value.Trim() : null;
    }

    private static Dictionary<int, string> PublishedNames(List<MatrixCategory> categories, Func<MatrixCategory, bool> isDistinct)
    {
        MatrixNameLedger ledger = new();
        // IDs only grow on merge, and a name depends only on its own category and lower IDs, so an append never renames one.
        return categories.OrderBy(c => c.Id).ToDictionary(c => c.Id, c => ledger.Name(c, isDistinct(c)));
    }

    private sealed class MatrixNameLedger
    {
        private readonly HashSet<string> _used = new(StringComparer.Ordinal);
        private readonly HashSet<string> _distinct = new(StringComparer.Ordinal);

        internal string Name(MatrixCategory category, bool isDistinct)
        {
            // A repeated label stays shared unless the category, or an earlier one holding that name, must stay distinct.
            if (!isDistinct && !_distinct.Contains(category.Label))
            {
                _used.Add(category.Label);
                return category.Label;
            }

            // Every qualified name stays distinct too, so a later label spelled like it cannot share it.
            var name = ReserveName(category, _used);
            _distinct.Add(name);
            return name;
        }
    }

    private static string ReserveName(MatrixCategory category, HashSet<string> used)
    {
        if (used.Add(category.Label))
        {
            return category.Label;
        }

        var qualified = $"{category.Label} ({category.Value})";
        var name = qualified;
        var suffix = 2;
        while (!used.Add(name))
        {
            name = $"{qualified} ({suffix++})";
        }

        return name;
    }
}
