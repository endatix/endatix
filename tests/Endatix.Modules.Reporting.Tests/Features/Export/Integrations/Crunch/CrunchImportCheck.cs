using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using CsvHelper;
using Endatix.Core.Entities;

namespace Endatix.Modules.Reporting.Tests.Features.Export.Integrations.Crunch;

/// <summary>
/// What Crunch checks when it imports a Shoji codebook with its CSV: every CSV header is a variable alias (or a
/// subvariable alias), every alias has a column, and every non-empty cell fits its variable's type. Crunch accepts an
/// empty cell as missing and rejects anything else that does not parse ("CSV numeric format error"). Every variable is
/// placed once: in <c>order</c>, folders included, or in <c>hidden</c>, never both ("FormId cannot be in multiple
/// orders"). Every folder has a name no sibling shares, and something in it. Every metadata key is its variable's alias
/// ("Inconsistent alias").
/// </summary>
internal static partial class CrunchImportCheck
{
    private static readonly string[] _datetimeFormats =
        ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ssZ", "yyyy-MM-ddTHH:mm:ss.FFFFFFFK", "yyyy-MM-dd"];

    public static IReadOnlyList<string> Problems(string shojiJson, string csv) =>
        Problems(shojiJson, csv, requiredAliases: null);

    /// <summary>
    /// The checks for a CSV exported with a column scope. The codebook is not scoped, so a variable outside the scope
    /// has no column; but every system key and every <paramref name="scopedAliases"/> entry (the scoped questions'
    /// aliases and the audience keys the export keeps) must have one, every header is a variable, and every cell fits it.
    /// </summary>
    public static IReadOnlyList<string> ScopedProblems(string shojiJson, string csv, IEnumerable<string> scopedAliases) =>
        Problems(shojiJson, csv, [.. SubmissionExportRow.SystemColumns.OrderedKeys, .. scopedAliases]);

    // With no required aliases, every Shoji alias needs a column.
    private static List<string> Problems(string shojiJson, string csv, IReadOnlyCollection<string>? requiredAliases)
    {
        var variables = VariablesByAlias(shojiJson);
        var (header, rows) = Read(csv);
        List<string> problems = [];
        problems.AddRange(header.Where(alias => !variables.ContainsKey(alias)).Select(alias => $"header '{alias}' has no Shoji variable"));
        problems.AddRange((requiredAliases ?? variables.Keys).Where(alias => !header.Contains(alias)).Select(alias => $"Shoji alias '{alias}' has no CSV column"));
        problems.AddRange(CellProblems(new Columns(header, variables), rows));
        problems.AddRange(PlacementProblems(shojiJson));
        return problems;
    }

    private static List<string> PlacementProblems(string shojiJson)
    {
        using var document = JsonDocument.Parse(shojiJson);
        var table = document.RootElement.GetProperty("body").GetProperty("table");
        var variables = table.GetProperty("metadata").EnumerateObject().Select(variable => variable.Name).ToHashSet(StringComparer.Ordinal);
        var ordered = ShojiOrder.Aliases(table.GetProperty("order"));
        List<string> hidden = table.TryGetProperty("hidden", out var hiddenAliases)
            ? [.. hiddenAliases.EnumerateArray().Select(alias => alias.GetString()!)]
            : [];
        HashSet<string> placed = [.. ordered, .. hidden];
        return
        [
            .. table.GetProperty("metadata").EnumerateObject()
                .Where(variable => variable.Value.GetProperty("alias").GetString() != variable.Name)
                .Select(variable => $"metadata key '{variable.Name}' has alias '{variable.Value.GetProperty("alias").GetString()}'"),
            .. placed.Where(alias => !variables.Contains(alias)).Select(alias => $"placed alias '{alias}' has no Shoji variable"),
            .. variables.Where(alias => !placed.Contains(alias)).Select(alias => $"Shoji alias '{alias}' is neither ordered nor hidden"),
            .. ordered.Intersect(hidden).Select(alias => $"Shoji alias '{alias}' is both hidden and ordered"),
            .. Repeated(ordered).Select(alias => $"Shoji alias '{alias}' is ordered more than once"),
            .. Repeated(hidden).Select(alias => $"Shoji alias '{alias}' is hidden more than once"),
            .. FolderProblems(table.GetProperty("order")),
        ];
    }

    // Reads every folder with TryGetProperty, so a malformed one is reported beside the other problems.
    private static IEnumerable<string> FolderProblems(JsonElement entities)
    {
        var folders = entities.EnumerateArray().Where(entry => entry.ValueKind == JsonValueKind.Object).ToList();
        var names = folders.Select(FolderName).ToList();
        foreach (var name in names.Where(string.IsNullOrWhiteSpace))
        {
            yield return "a folder has no name";
        }

        foreach (var name in Repeated(names.Where(name => !string.IsNullOrWhiteSpace(name))))
        {
            yield return $"folder '{name}' has a sibling of the same name";
        }

        foreach (var folder in folders)
        {
            if (!folder.TryGetProperty("entities", out var children) || children.ValueKind != JsonValueKind.Array)
            {
                yield return $"folder '{FolderName(folder)}' has no entities";
                continue;
            }

            if (children.GetArrayLength() == 0)
            {
                yield return $"folder '{FolderName(folder)}' is empty";
            }

            foreach (var problem in FolderProblems(children))
            {
                yield return problem;
            }
        }
    }

    private static string FolderName(JsonElement folder) =>
        folder.TryGetProperty("group", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()! : string.Empty;

    private static IEnumerable<string> Repeated(IEnumerable<string> aliases) =>
        aliases.GroupBy(alias => alias, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => group.Key);

    /// <summary>The CSV header and the Shoji variable each alias names.</summary>
    private sealed record Columns(IReadOnlyList<string> Header, IReadOnlyDictionary<string, JsonElement> Variables);

    private static IEnumerable<string> CellProblems(Columns columns, IReadOnlyList<string[]> rows) =>
        rows.SelectMany((row, index) => RowProblems(columns, row, line: index + 2));

    private static IEnumerable<string> RowProblems(Columns columns, string[] row, int line)
    {
        for (var field = 0; field < columns.Header.Count; field++)
        {
            var alias = columns.Header[field];
            var value = field < row.Length ? row[field] : string.Empty;
            if (columns.Variables.TryGetValue(alias, out var variable) && !Fits(variable, value))
            {
                yield return $"line {line}, field {field + 1} ({alias}, {TypeOf(variable)}): '{value}'";
            }
        }
    }

    private static bool Fits(JsonElement variable, string value) =>
        value.Length == 0 ||
        TypeOf(variable) switch
        {
            "numeric" or "numeric_array" => Number().IsMatch(value),
            "datetime" => DateTime.TryParseExact(value, _datetimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out _),
            "categorical" or "categorical_array" or "multiple_response" => IsCategoryId(variable, value),
            _ => true,
        };

    private static bool IsCategoryId(JsonElement variable, string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) &&
        variable.GetProperty("categories").EnumerateArray().Any(category => category.GetProperty("id").GetInt32() == id);

    private static string TypeOf(JsonElement variable) => variable.GetProperty("type").GetString()!;

    private static Dictionary<string, JsonElement> VariablesByAlias(string shojiJson)
    {
        using var document = JsonDocument.Parse(shojiJson);
        var metadata = document.RootElement.GetProperty("body").GetProperty("table").GetProperty("metadata");
        Dictionary<string, JsonElement> variables = new(StringComparer.Ordinal);
        foreach (var variable in metadata.EnumerateObject().Select(entry => entry.Value.Clone()))
        {
            foreach (var alias in AliasesOf(variable))
            {
                variables[alias] = variable;
            }
        }

        return variables;
    }

    // An array variable is imported from one CSV column per subvariable.
    private static IEnumerable<string> AliasesOf(JsonElement variable) =>
        variable.TryGetProperty("subvariables", out var subvariables)
            ? subvariables.EnumerateArray().Select(subvariable => subvariable.GetProperty("alias").GetString()!)
            : [variable.GetProperty("alias").GetString()!];

    /// <summary>The CSV's header and rows, quoted fields unquoted.</summary>
    internal static (List<string> Header, List<string[]> Rows) Read(string csv)
    {
        using var reader = CsvReader.Create(new StringReader(csv), new CsvReaderOptions
        {
            Separator = ',',
            HasHeader = false,
        });
        List<string[]> records = [];
        while (reader.Read())
        {
            var fields = new string[reader.FieldCount];
            for (var i = 0; i < fields.Length; i++)
            {
                fields[i] = reader.GetString(i);
            }

            records.Add(fields);
        }

        return ([.. records[0]], records.Skip(1).ToList());
    }

    [GeneratedRegex(@"^-?\d+(\.\d+)?([eE][-+]?\d+)?$")]
    private static partial Regex Number();
}
