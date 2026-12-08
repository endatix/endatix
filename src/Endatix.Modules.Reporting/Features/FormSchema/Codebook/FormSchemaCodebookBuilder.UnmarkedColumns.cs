using System.Text.Json;
using Endatix.Modules.Reporting.Features.FormSchema.Choices;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Endatix.Modules.Reporting.Shared.SurveyJs;

namespace Endatix.Modules.Reporting.Features.FormSchema.Codebook;

internal static partial class FormSchemaCodebookBuilder
{
    /// <summary>
    /// Re-runs the writer from before typed matrix codes on one past revision of a matrix, with the typed writer
    /// beside it, so a stored unmarked book can be matched to the typed codes behind its IDs. Runs only while
    /// <see cref="MatrixRevisionHistory"/> proves a stored book; never on today's definition as a guess.
    /// </summary>
    internal static UnmarkedColumnsReplay ReplayUnmarkedColumns(JsonElement matrix)
    {
        var replayed = WriteQuestionEntry(writer => WriteUnmarkedColumns(writer, matrix)).GetProperty(SurveyJsPropertyNames.Columns);
        var typed = WriteQuestionEntry(writer => WriteMatrixColumns(writer, matrix)).GetProperty(SurveyJsPropertyNames.Columns);
        // Primitive numbers and valueless localized labels that the unmarked writer omitted never got an ID.
        var published = typed.EnumerateArray()
            .Where(column => column.GetProperty(FormSchemaCodebookPropertyNames.Id).GetInt32() <= replayed.GetArrayLength());
        return new(replayed, JsonSerializer.SerializeToElement(published));
    }

    internal static JsonElement? HistoricalRadio(string definition, string name)
    {
        using var doc = FormSchemaCompiler.ReadHistoricalDefinition(definition);
        if (doc?.RootElement is not { } root || !ReadableLayout(root, name) || CopyDefinition.Of(root).SharedNames.Contains(name))
        {
            throw new MatrixHistoryRequiredException(name);
        }

        if (!CollectQuestionElements(root).TryGetValue(name, out var question))
        {
            return null;
        }

        return IsRadioMatrix(question.Element) && question.Element.TryGetColumns(out _)
            ? question.Element.Clone() : throw new MatrixHistoryRequiredException(name);
    }

    private static readonly string[] _containers =
        [SurveyJsPropertyNames.Pages, SurveyJsPropertyNames.Elements, SurveyJsPropertyNames.TemplateElements, SurveyJsPropertyNames.DetailElements];

    // A broken container or a different question using the same answer key is not evidence of absence.
    private static bool ReadableLayout(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object &&
        (node.GetSurveyJsName() == name || node.GetSurveyJsValueName() != name) &&
        _containers.All(key => !node.TryGetProperty(key, out var children) ||
            (children.ValueKind == JsonValueKind.Array && children.EnumerateArray().All(child => ReadableLayout(child, name))));

    internal static JsonElement HistoricalStringMatrix(JsonElement matrix, string name)
    {
        var columns = matrix.GetProperty(SurveyJsPropertyNames.Columns);
        var categories = SurveyJsChoiceHelper.RadioMatrixCategories(matrix).ToList();
        var values = categories.Select(c => c.Value).ToList();
        if (categories.Exists(c => !IsLiteralString(c)) || values.Distinct(StringComparer.Ordinal).Count() != columns.GetArrayLength())
        {
            throw new MatrixHistoryRequiredException(name);
        }

        return WriteQuestionEntry(writer =>
        {
            writer.WriteString(FormSchemaCodebookPropertyNames.ExportShape, FormSchemaCodebookExportShape.CategoricalArray.Name);
            WriteMatrixColumns(writer, matrix);
        });
    }

    private static bool IsLiteralString(SurveyJsChoiceHelper.MatrixCategory category)
    {
        var column = category.Element;
        var literal = column.ValueKind == JsonValueKind.Object ? column.TryGetPropertyValue(SurveyJsPropertyNames.Value) : column;
        return literal is { ValueKind: JsonValueKind.String } text && text.GetString() == category.Value;
    }

    /// <summary>
    /// The writer before typed matrix codes: each column gets a label and an ordinal ID, and no typed code, which is
    /// why the typed code behind a stored ID is unknown.
    /// Used only to replay past revisions, never to guess codes from today's definition.
    /// </summary>
    private static void WriteUnmarkedColumns(Utf8JsonWriter writer, JsonElement element)
    {
        writer.WriteStartArray(SurveyJsPropertyNames.Columns);
        var id = 1;
        foreach (var (value, text, column) in SurveyJsChoiceHelper.EnumerateMatrixColumns(element))
        {
            var labels = SurveyJsLocalizationHelper.ReadLocalizedStrings(column, SurveyJsPropertyNames.Text);
            WriteChoice(writer, value, id++, labels, text);
        }

        writer.WriteEndArray();
    }
}
