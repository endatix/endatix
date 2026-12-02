using System.Text.Json;

namespace Endatix.Modules.Reporting.Features.FormSchema.Choices;

/// <summary>A normalized answer: the stored values ("other" for typed text), plus the Other text if any.</summary>
internal sealed class SelectAnswer
{
    private readonly IReadOnlyList<Token> _tokens;
    private readonly JsonElement? _single;

    internal SelectAnswer(IReadOnlyList<Token> tokens, JsonElement? otherText, JsonElement? single)
    {
        _tokens = tokens;
        _single = single;
        OtherText = otherText;
        Values = tokens.Select(token => token.Value).ToList();
    }

    public static SelectAnswer Empty { get; } = new([], null, null);

    public IReadOnlyList<string> Values { get; }

    public JsonElement? OtherText { get; }

    /// <summary>Whether the answer holds the choice: ordinal on the trimmed value, ignoring case for a boolean answer.</summary>
    public bool Has(string choiceValue)
    {
        var normalized = choiceValue.Trim();
        return _tokens.Any(token => string.Equals(
            token.Value,
            normalized,
            token.FromBoolean ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }

    /// <summary>
    /// A single-select cell: the stored value as SurveyJS wrote it, the value of a <c>{value, comment}</c> object, or
    /// "other" for typed Other text. An array (a multi-select without inline choices) stays as it is.
    /// </summary>
    public JsonElement? SingleValueJson() => _single;

    public JsonElement? CommentFor(string choiceValue) =>
        _tokens.FirstOrDefault(token => token.Value == choiceValue.Trim()).Comment is { ValueKind: JsonValueKind.String } text
            ? text : null;

    internal readonly record struct Token(string Value, bool FromBoolean, JsonElement? Element)
    {
        public JsonElement? Comment { get; init; }
    }
}
