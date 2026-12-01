using System.Text.Json;
using System.Text.Json.Nodes;
using Endatix.Modules.Reporting.Contracts.Export;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Features.Export.Integrations.Crunch.Shoji;

internal sealed record ShojiPanelAliases(PanelExportColumns Native, Dictionary<string, string>? WireAliases, string Separator)
{
    public static ShojiPanelAliases? Of(FormSchemaEntity schema, ExportFormatSettings settings, IColumnAliasTransformerRegistry? registry)
    {
        if (settings.SpecialChoiceCodes is null)
        {
            return null;
        }
        // Aliases follow the CSV's column plan whenever codes are set; only an Other-text companion, which csv-shoji
        // names on its own separator, moves the default separator to the Crunch one.
        using var doc = JsonDocument.Parse(schema.Codebook);
        var catalog = new CrunchQuestions(doc.RootElement, settings.SpecialChoiceCodes, FormSchemaFlatteningMap.FromJson(schema.FlatteningMap));
        var separator = WrittenSeparator(catalog, settings);
        var native = Columns(ColumnAliasProfile.Native);
        return new(native, settings.AliasProfile == ColumnAliasProfile.Native ? null : Columns(settings.AliasProfile).AliasesFrom(native), separator);

        PanelExportColumns Columns(ColumnAliasProfile profile) => new(ExportColumnPlanBuilder.Build(schema,
            new ExportColumnPlanRequest(settings.Locale, profile, KeySeparator: separator, AliasRegistry: registry, ReadWithShojiCodebook: true)), catalog, separator);
    }

    /// <summary>The separator the codebook is written with: the Crunch one in place of the default once a companion exists.</summary>
    public static string SeparatorFor(FormSchemaEntity schema, ExportFormatSettings settings)
    {
        if (settings.SpecialChoiceCodes is null)
        {
            return settings.KeySeparator;
        }
        using var doc = JsonDocument.Parse(schema.Codebook);
        return WrittenSeparator(new CrunchQuestions(doc.RootElement, settings.SpecialChoiceCodes, FormSchemaFlatteningMap.FromJson(schema.FlatteningMap)), settings);
    }

    private static string WrittenSeparator(CrunchQuestions catalog, ExportFormatSettings settings) =>
        catalog.OtherTextKeys.Count > 0 && settings.KeySeparator == ExportFormatSettings.DefaultKeySeparator
            ? ExportFormatSettings.InterimCrunchKeySeparator : settings.KeySeparator;

    // Crunch requires each metadata key to equal its variable's alias and reads CSV columns by that alias, so a
    // renamed variable is re-keyed under its wire alias, and order (folders included) and hidden follow the key.
    public string Apply(string shoji)
    {
        if (WireAliases is null)
        {
            return shoji;
        }
        var root = JsonNode.Parse(shoji)!;
        var table = root["body"]!["table"]!;
        var metadata = table["metadata"]!.AsObject();
        var variables = metadata.Select(kv => (kv.Key, Variable: kv.Value!)).ToList();
        metadata.Clear();
        Dictionary<string, string> keys = new(StringComparer.Ordinal);
        foreach (var (key, variable) in variables)
        {
            var alias = ApplyVariable(variable) ?? key;
            keys[key] = alias;
            metadata.Add(alias, variable);
        }
        Rekey(table["order"], keys);
        Rekey(table["hidden"], keys);
        return root.ToJsonString();
    }

    // The wire alias of a variable re-aliased as a whole; an array variable keeps its own alias and renames its subvariables.
    private string? ApplyVariable(JsonNode variable)
    {
        if (variable["subvariables"] is not JsonArray children)
        {
            return ApplyAlias(variable);
        }
        foreach (var child in children)
        {
            ApplyAlias(child!);
        }
        return null;
    }

    private string? ApplyAlias(JsonNode variable)
    {
        if ((string?)variable["alias"] is not { } name || !WireAliases!.TryGetValue(name, out var alias))
        {
            return null;
        }
        variable["alias"] = alias;
        return alias;
    }

    private static void Rekey(JsonNode? entities, Dictionary<string, string> keys)
    {
        if (entities is not JsonArray array)
        {
            return;
        }
        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is JsonObject folder)
            {
                Rekey(folder["entities"], keys);
            }
            else if (array[i] is JsonValue value && value.TryGetValue<string>(out var key) && keys.TryGetValue(key, out var alias))
            {
                array[i] = alias;
            }
        }
    }
}
