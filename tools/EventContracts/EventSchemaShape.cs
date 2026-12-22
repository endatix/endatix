using System.Text.Json;

namespace Endatix.EventContracts;

/// <summary>Refuses what the generated record would silently not follow: the generator itself takes almost any schema.</summary>
internal static class EventSchemaShape
{
    private static readonly string[] _rootKeywords = ["$schema", "$id", "title", "description", "type", "required", "properties"];
    private static readonly string[] _textKeywords = ["description", "type", "pattern", "enum"];
    private static readonly string[] _listKeywords = ["description", "type", "minItems", "uniqueItems", "items"];

    public static void Check(JsonElement schema)
    {
        ThrowIf(UnknownKeyword(schema, _rootKeywords), "the schema");
        foreach (var field in schema.GetProperty("properties").EnumerateObject())
        {
            ThrowIf(FieldProblem(field.Value), $"the field '{field.Name}'");
        }
    }

    private static string? FieldProblem(JsonElement field) => TypeOf(field) switch
    {
        "string" => UnknownKeyword(field, _textKeywords),
        "array" => UnknownKeyword(field, _listKeywords) ?? ListProblem(field),
        "" => UnknownKeyword(field, _textKeywords) ?? "no type",
        var other => $"the type '{other}'"
    };

    private static string? ListProblem(JsonElement list)
    {
        var items = list.GetProperty("items");
        return TypeOf(items) == "string" && items.TryGetProperty("enum", out _)
            && list.GetProperty("minItems").GetInt32() == 1 && list.GetProperty("uniqueItems").GetBoolean()
                ? UnknownKeyword(items, _textKeywords)
                : "a list other than fixed values with minItems 1 and uniqueItems true";
    }

    private static string TypeOf(JsonElement schema) => schema.TryGetProperty("type", out var type) ? type.ToString() : "";

    private static string? UnknownKeyword(JsonElement schema, string[] known) =>
        schema.EnumerateObject().Select(keyword => keyword.Name).Except(known).FirstOrDefault() is { } unknown
            ? $"the keyword '{unknown}'"
            : null;

    private static void ThrowIf(string? problem, string where)
    {
        if (problem is not null)
        {
            throw new InvalidOperationException($"{where} has {problem}, which is not supported. See src/Endatix.Messaging/README.md.");
        }
    }
}
