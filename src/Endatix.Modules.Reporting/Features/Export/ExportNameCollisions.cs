using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Exporting.ColumnDefinitions;
using Endatix.Modules.Reporting.Contracts.Export;
using Endatix.Modules.Reporting.Features.Export.Integrations.Crunch;
using Endatix.Modules.Reporting.Features.Export.Integrations.Crunch.Shoji;
using Endatix.Modules.Reporting.Features.Export.Tabular;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Endatix.Modules.Reporting.Shared.SurveyJs;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Features.Export;

/// <summary>
/// What an export name stands for: the question it comes from, whether the export generated it and, for a column
/// built from the question, which one.
/// </summary>
internal enum ExportNameKind
{
    Ordinary,
    Companion,
    GroupParent,
    Subvariable,
    Bound,
    System,
}

internal sealed record ExportNameMeaning(string Question, ExportNameKind Kind, string? Column = null)
{
    public bool IsGenerated => Kind is not ExportNameKind.Ordinary;

    public override string ToString() => Kind switch
    {
        ExportNameKind.Companion => $"the Other text of question '{Question}'",
        ExportNameKind.GroupParent => $"the variable that groups question '{Question}'",
        ExportNameKind.Subvariable => Column is null ? $"a column of question '{Question}'" : $"column '{Column}' of question '{Question}'",
        ExportNameKind.Bound => $"a min or max column of range question '{Question}'",
        ExportNameKind.System => $"the submission's '{Question}' column",
        _ => $"question '{Question}'",
    };

    // One question can own several names of different kinds (a tagbox's text column and its group), but not two of one
    // kind (two choices that land on one header); a companion or a submission column never shares its name.
    public bool Contests(ExportNameMeaning other) =>
        this != other && (Question != other.Question || Kind == other.Kind || Exclusive || other.Exclusive);

    private bool Exclusive => Kind is ExportNameKind.Companion or ExportNameKind.System;
}

/// <summary>One export name that two meanings would share under one naming profile and key separator.</summary>
internal sealed record ExportNameCollision(
    string Name,
    ExportNameMeaning First,
    ExportNameMeaning Second,
    ColumnAliasProfile Profile,
    string Separator)
{
    /// <summary>The guide section on recovery: what a rename clears, and the routes once the clashing version has responses.</summary>
    [SuppressMessage("csharpsquid", "S1075:URIs should not be hardcoded",
        Justification = "A documentation link shown in an error message. It does not vary by environment, and making "
                      + "it configurable would let an operator break the help text without noticing.")]
    private const string GUIDE_URL = "https://docs.endatix.com/docs/developers/api/special-answers-in-exports#refused-export-names";

    /// <summary>The question to rename: an ordinary question when one is involved, since generated names follow it.</summary>
    public string Rename => (First.IsGenerated && !Second.IsGenerated ? Second : First).Question;

    public ValidationError Error() => new(
        $"Export name '{Name}' ({Profile.ToString().ToLowerInvariant()} names, separator '{Separator}') would mean both {First} and {Second}. " +
        $"To fix it, {Advice}; otherwise see {GUIDE_URL}.")
    {
        Identifier = "exportNames",
    };

    // Two columns of one question (two choices on one header) move together when the question is renamed.
    private string Advice => First.Question == Second.Question && First.Kind == Second.Kind
        ? $"change one of the choice values of question '{First.Question}' before that form version has responses, or change the key separator"
        : $"rename question '{Rename}' before that form version has responses";
}

/// <summary>
/// The file whose names are checked: a Crunch-shaped tabular export (CSV, JSON, XLSX), the Shoji codebook, or a tabular
/// export in native shapes, which generates no name of its own and is checked only for two columns on one header.
/// </summary>
internal enum ExportNameFile
{
    Tabular,
    ShojiCodebook,
    PlainTabular,
}

/// <summary>What <see cref="ExportNameCollisions.Find"/> reads: the compiled schema, the format's resolved settings and the file.</summary>
internal sealed record ExportNameRequest(
    FormSchemaEntity Schema,
    ExportFormatSettings Settings,
    ExportNameFile File,
    IColumnAliasTransformerRegistry? Registry = null)
{
    internal string? WireKey { get; init; }

    internal static ExportNameRequest ForDownload(FormSchemaEntity schema, (string WireKey, ExportFormatSettings Settings) format,
        IColumnAliasTransformerRegistry? registry)
    {
        var settings = EffectiveSettings(format.WireKey, format.Settings);
        if (ShojiCodebookExportDataSource.Capabilities.Any(c => c.WireKey == format.WireKey))
        {
            // The same separator the Shoji export writes with (ShojiDatasetExport.Collisions).
            return new(schema, settings with { KeySeparator = ShojiPanelAliases.SeparatorFor(schema, settings) },
                ExportNameFile.ShojiCodebook, registry);
        }
        return new(schema, settings, TabularExportDataSource.NameFile(format.WireKey, settings), registry) { WireKey = format.WireKey };
    }

    internal static ExportFormatSettings EffectiveSettings(string wireKey, ExportFormatSettings settings) =>
        TabularExportDataSource.ApplyShojiCsvDefaults(wireKey, settings);

    internal static string WrittenName(string? wireKey, string key) =>
        string.Equals(wireKey, "json", StringComparison.OrdinalIgnoreCase)
            ? ColumnDefinition<SubmissionExportRow>.GetJsonPropertyName(key) : key;
}

/// <summary>
/// The names a Crunch-shaped export generates (panel Other companions, group parents and their subvariables) are
/// fixed by the question they come from, so an export where another question lands on one is refused instead of
/// renamed. Any tabular file is refused too where two of its columns would share a header. Pure: it reads the schema
/// and settings and exports nothing, so a dry run can call it.
/// </summary>
internal static class ExportNameCollisions
{
    public static IReadOnlyList<ExportNameCollision> Find(ExportNameRequest request)
    {
        var (schema, settings, _, _) = request;
        var map = FormSchemaFlatteningMap.FromJson(schema.FlatteningMap);
        using var book = JsonDocument.Parse(schema.Codebook);
        Names names = new(request, map, new CrunchQuestions(book.RootElement, settings.SpecialChoiceCodes, map));
        // A Crunch-shaped file pairs with the codebook. Its submission variables and group parents keep native keys in
        // every profile, and without codes so does every other variable; with codes the rest are keyed by the profile's
        // aliases. The native pass stays for both cases, so it may refuse a name only the uncoded codebook would share.
        ColumnAliasProfile[] profiles = settings.AliasProfile == ColumnAliasProfile.Native || request.File is ExportNameFile.PlainTabular
            ? [settings.AliasProfile] : [ColumnAliasProfile.Native, settings.AliasProfile];
        var paired = profiles.SelectMany(profile => Contested(names.In(profile), profile, settings.KeySeparator));
        if (!string.Equals(request.WireKey, "json", StringComparison.OrdinalIgnoreCase))
        {
            return [.. paired];
        }
        var properties = Contested(names.JsonProperties(), settings.AliasProfile, settings.KeySeparator);
        // One acknowledgement per contested name. When both passes contest it, describe the
        // actual JSON property before falling back to the unscoped paired name.
        return request.File == ExportNameFile.PlainTabular
            ? [.. properties] : [.. properties.Concat(paired).DistinctBy(c => (c.Name, c.Profile, c.Separator))];
    }

    /// <summary>Every name one export file builds, ordinary and generated, with what it stands for.</summary>
    private sealed class Names(ExportNameRequest request, MergedFormSchema map, CrunchQuestions catalog)
    {
        private readonly ExportFormatSettings _settings = request.Settings;

        private readonly Dictionary<string, FormSchemaColumn> _columns = map.Columns
            .GroupBy(column => column.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        // Shoji keeps group parents under their native alias in every profile.
        private readonly List<(string Alias, ExportNameMeaning Meaning)> _parents = [.. ShojiCodebookGenerator
            .GroupParentAliases(map, catalog.Entries, request.Settings.KeySeparator)
            .Select(parent => (parent.Alias, new ExportNameMeaning(Question(parent.Column), ExportNameKind.GroupParent)))];

        // Shoji writes every range slider as its min and max variables, also where native names keep it whole in the CSV.
        private readonly List<(string Alias, ExportNameMeaning Meaning)> _bounds = [.. ShojiCodebookGenerator
            .RangeBoundAliases(map, catalog.Entries, request.Settings.KeySeparator)
            .Select(bound => (bound.Alias, new ExportNameMeaning(bound.Question, ExportNameKind.Bound)))];

        public IEnumerable<(string Alias, ExportNameMeaning Meaning)> In(ColumnAliasProfile profile)
        {
            var plan = ExportColumnPlanBuilder.Build(request.Schema, PlanRequest(profile));
            var keys = plan.Columns.DistinctBy(column => column.CanonicalKey, StringComparer.Ordinal)
                .ToDictionary(column => column.CanonicalKey, column => column.ExportKey, StringComparer.Ordinal);
            HashSet<string> seen = new(StringComparer.Ordinal);
            var written = WritesSystemColumns(profile);
            return plan.Columns.Select(column => (column.ExportKey, Meaning(column, seen, written)))
                .Concat(WritesParents(profile) ? _parents : [])
                .Concat(request.File is ExportNameFile.ShojiCodebook && profile is ColumnAliasProfile.Native ? _bounds : [])
                .Concat(request.File is ExportNameFile.PlainTabular ? [] : catalog.OtherTextKeys.Keys.Select(parent => (
                    PanelExportColumns.CompanionName(keys[parent], _settings.KeySeparator),
                    new ExportNameMeaning(Question(_columns[parent]), ExportNameKind.Companion))));
        }

        public IEnumerable<(string Alias, ExportNameMeaning Meaning)> JsonProperties()
        {
            var planRequest = PlanRequest(_settings.AliasProfile) with { ColumnScope = Scope() };
            var plan = ExportColumnPlanBuilder.Build(request.Schema, planRequest);
            HashSet<string> seen = new(StringComparer.Ordinal);
            return plan.Columns.Select(column => (ExportNameRequest.WrittenName("json", column.ExportKey), Meaning(column, seen, true)));
        }

        // A tabular file writes submission columns under the headers of the profile it is written with. The codebook
        // writes them first under their native keys in every profile, so a question on one of those keys would be dropped.
        // A profile alias cannot take a submission key a native name does not already take, so the native pass holds them.
        private bool WritesSystemColumns(ColumnAliasProfile profile) => request.File is ExportNameFile.ShojiCodebook
            ? profile is ColumnAliasProfile.Native
            : profile == _settings.AliasProfile;

        // Only the Shoji codebook writes group parents. They keep their native key, so they sit next to a profile's
        // aliases only once codes make the codebook key its other variables by that profile's aliases.
        private bool WritesParents(ColumnAliasProfile profile) =>
            request.File is ExportNameFile.ShojiCodebook &&
            (profile is ColumnAliasProfile.Native || _settings.SpecialChoiceCodes is not null);

        // A native file writes only its scoped columns, as the export builds them. A Crunch-shaped file and the codebook
        // are checked unscoped: the codebook is not scoped, and companions are named from the unscoped plan.
        private ExportColumnPlanRequest PlanRequest(ColumnAliasProfile profile)
        {
            var plain = request.File is ExportNameFile.PlainTabular;
            var scope = plain ? Scope() : null;
            return new(_settings.Locale, profile, scope, _settings.KeySeparator, request.Registry,
                ReadWithShojiCodebook: !plain, RequireUniqueKeys: false);
        }

        private HashSet<string>? Scope() => _settings.ColumnScope?.ToHashSet(StringComparer.Ordinal);

        // A submission column contests its name only in the pass that writes it (WritesSystemColumns). The map holds
        // each key once, so a later plan column on a canonical key is a projected range bound.
        private ExportNameMeaning Meaning(ExportColumnDefinition column, HashSet<string> seen, bool written)
        {
            if (column.Source is ExportColumnSource.System && written)
            {
                return new(column.CanonicalKey, ExportNameKind.System);
            }

            return seen.Add(column.CanonicalKey) ? Meaning(column.CanonicalKey) : Projected(column.CanonicalKey);
        }

        private ExportNameMeaning Meaning(string canonicalKey)
        {
            if (_columns.TryGetValue(canonicalKey, out var column))
            {
                // Only a question's own column carries its name; a choice, row, item or panel-iteration column is built from it.
                return column.Key == Question(column)
                    ? new(Question(column), ExportNameKind.Ordinary)
                    : new(Question(column), ExportNameKind.Subvariable, column.Key);
            }

            // A range slider's min and max columns are generated from its own key.
            return Bound(canonicalKey) ?? new(canonicalKey, ExportNameKind.Ordinary);
        }

        // A range bound projected onto a question's key (s__min).
        private ExportNameMeaning Projected(string canonicalKey) => Bound(canonicalKey) ?? Meaning(canonicalKey);

        private ExportNameMeaning? Bound(string canonicalKey) =>
            IsBound(canonicalKey) && _columns.TryGetValue(ExportKeyTransformer.RemoveLastSegment(canonicalKey), out var slider)
                ? new(Question(slider), ExportNameKind.Bound)
                : null;

        private static bool IsBound(string canonicalKey) =>
            canonicalKey.EndsWith(ExportPathBuilder.SEGMENT_DELIMITER + "min", StringComparison.Ordinal) ||
            canonicalKey.EndsWith(ExportPathBuilder.SEGMENT_DELIMITER + "max", StringComparison.Ordinal);

        private static string Question(FormSchemaColumn column) => column.SourceQuestion ?? column.Key;
    }

    /// <summary>The 400 an export returns: one error per contested name, each with both meanings and the question to rename.</summary>
    public static Result<T> Refusal<T>(IReadOnlyList<ExportNameCollision> collisions)
    {
        List<ValidationError> errors = [.. collisions.Select(collision => collision.Error())];
        return Result<T>.Invalid((IEnumerable<ValidationError>)errors);
    }

    private static IEnumerable<ExportNameCollision> Contested(
        IEnumerable<(string Alias, ExportNameMeaning Meaning)> names,
        ColumnAliasProfile profile,
        string separator)
    {
        foreach (var group in names.GroupBy(name => name.Alias, StringComparer.Ordinal))
        {
            var meanings = group.Select(name => name.Meaning).Distinct().ToList();
            var contested = meanings.SelectMany(first => meanings.Where(first.Contests).Select(second => (first, second))).FirstOrDefault();
            if (contested.first is not null)
            {
                yield return new(group.Key, contested.first, contested.second, profile, separator);
            }
        }
    }
}
