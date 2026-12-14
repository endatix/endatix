using System.Text.Json;
using Endatix.Modules.Reporting.Configuration;
using Endatix.Modules.Reporting.Features.FormSchema.Codebook;
using Endatix.Modules.Reporting.Features.FormSchema.FlattenedFormDefinition;
using Endatix.Modules.Reporting.Features.FormSchema.Personalization;
using Endatix.Modules.Reporting.Features.FormSchema.SubmitterProfile;
using Endatix.Modules.Reporting.Features.SearchCopy;
using Endatix.Modules.Reporting.Shared.SurveyJs;

namespace Endatix.Modules.Reporting.Features.FormSchema.FormSchema;

/// <summary>
/// Compiles SurveyJS form definitions into form schemas and codebooks.
/// Supports append-only <see cref="FormSchemaCompileMode.Merge"/> and full
/// <see cref="FormSchemaCompileMode.Replace"/> from the current definition.
/// </summary>
/// <remarks>
/// <para>Not sealed, and <see cref="CompilePersisted"/> is virtual, so a test can count the compiles a rebuild makes.</para>
/// <para>
/// A definition compiles to its own columns only. The configured submitter profile columns
/// (<see cref="SubmitterProfileColumns"/>) join a schema the way audience columns do: a flatten appends them at the
/// schema's own revision, so a field listed later never makes a compile from an older definition.
/// </para>
/// </remarks>
internal class FormSchemaCompiler(
    SchemaCompilationLimits? limits = null,
    SubmitterProfileFields? submitterProfileFields = null)
{
    private readonly SchemaCompilationLimits _limits = limits ?? SchemaCompilationLimits.Default;
    private readonly SubmitterProfileFields _submitterProfileFields = submitterProfileFields ?? SubmitterProfileFields.None;
    private readonly ReportingOptions? _options;

    public FormSchemaCompiler(ReportingOptions options, SubmitterProfileFields fields)
        : this(new SchemaCompilationLimits { MaxQuestions = options.MaxQuestions }, fields) => _options = options;

    private FormSchemaCompiler(FormSchemaCompiler source, int maxQuestions)
        : this(source._limits with { MaxQuestions = maxQuestions }, source._submitterProfileFields) => _options = source._options;

    internal FormSchemaCompiler ForTenant(long tenantId)
    {
        var limit = _options?.GetMaxQuestions(tenantId) ?? _limits.MaxQuestions;
        return limit == _limits.MaxQuestions ? this : new(this, limit);
    }

    public MergedFormSchema Compile(JsonElement definition, MergedFormSchema? existing = null) =>
        Merge(FormDefinitionFlattener.Flatten(definition, _limits, existing), existing);

    public MergedFormSchema Compile(string definitionJson, MergedFormSchema? existing = null)
    {
        using var definition = JsonDocument.Parse(definitionJson);
        return Compile(definition.RootElement, existing);
    }

    /// <summary>One column per configured submitter profile field, in the configured order.</summary>
    public IReadOnlyList<FormSchemaColumn> SubmitterProfileColumns => _submitterProfileFields.Columns;

    private MergedFormSchema Merge(IReadOnlyList<FormSchemaColumn> currentColumns, MergedFormSchema? existing) =>
        existing is null
            ? new MergedFormSchema(currentColumns)
            : existing.MergeAppendOnly(currentColumns, _limits);

    public virtual FormSchemaCompileResult CompilePersisted(
        string definitionJson,
        string? existingFlatteningMapJson = null,
        string? existingCodebookJson = null,
        FormSchemaCompileMode mode = FormSchemaCompileMode.Merge) =>
        CompileCore(definitionJson, new(existingFlatteningMapJson, mode,
            new CodebookSource(mode == FormSchemaCompileMode.Replace ? null : existingCodebookJson)));

    /// <summary>
    /// A merge compile that may prove a stored unmarked matrix book from the form's revision history. Runs only when
    /// a plain merge refused with <see cref="MatrixHistoryRequiredException"/>: the writer before typed matrix codes
    /// stored only a label and an ordinal, so the typed code behind each stored ID is unknown. It never guesses those
    /// codes from today's definition.
    /// </summary>
    internal FormSchemaCompileResult CompileMergeWithHistory(string definitionJson, PersistedSchemaJson stored, MatrixRevisionHistory history) =>
        CompileCore(definitionJson, new(stored.FlatteningMap, FormSchemaCompileMode.Merge, new CodebookSource(stored.Codebook, history)));

    private sealed record CompilationBase(string? Map, FormSchemaCompileMode Mode, CodebookSource Codebook);

    private FormSchemaCompileResult CompileCore(string definitionJson, CompilationBase previous)
    {
        using var definition = JsonDocument.Parse(definitionJson);
        var existingFlatteningMap = string.IsNullOrWhiteSpace(previous.Map) ? null : FormSchemaFlatteningMap.FromJson(previous.Map);

        var currentColumns = FormDefinitionFlattener.Flatten(definition.RootElement, _limits, existingFlatteningMap);
        var merged = Merge(currentColumns, previous.Mode == FormSchemaCompileMode.Replace ? null : existingFlatteningMap);
        var built = FormSchemaCodebookBuilder.Build(
            definition.RootElement,
            merged.WithCurrentColumns(currentColumns),
            previous.Codebook);
        (merged, var codebookJson) = MatrixStringOrdinals.Apply(
            merged, built, previous.Mode == FormSchemaCompileMode.Replace ? null : existingFlatteningMap);
        var flatteningMapJson = FormSchemaFlatteningMap.ToJson(merged);
        var locales = SurveyJsLocalizationHelper.DiscoverLocales(definition.RootElement);
        var localesJson = JsonSerializer.Serialize(locales);

        return new FormSchemaCompileResult(
            flatteningMapJson, codebookJson, localesJson, merged, SearchableColumns.In(definition.RootElement, merged, codebookJson));
    }

    /// <summary>
    /// Adds audience columns to a persisted schema and compiles it again from its definition, so the codebook
    /// describes them. Never drops a column.
    /// </summary>
    public FormSchemaCompileResult IncludePersonalization(
        string definitionJson,
        PersistedSchemaJson existing,
        IReadOnlyList<FormSchemaColumn> columns)
    {
        var map = IncludePersonalizationColumns(FormSchemaFlatteningMap.FromJson(existing.FlatteningMap), columns);
        return CompilePersisted(definitionJson, FormSchemaFlatteningMap.ToJson(map), existing.Codebook, FormSchemaCompileMode.Merge);
    }

    /// <summary>Adds audience columns to a parsed map, without a compile; throws when the map would exceed a limit.</summary>
    public MergedFormSchema IncludePersonalizationColumns(MergedFormSchema map, IReadOnlyList<FormSchemaColumn> columns) =>
        PersonalizationColumns.IncludeIn(map, columns, _limits);

    /// <summary>
    /// Whether a persisted flattening map already has every column the definition compiles to, so merging the
    /// definition into it would add none.
    /// </summary>
    public bool HasColumnsFor(string flatteningMapJson, string definitionJson)
    {
        using var submitted = ReadHistoricalDefinition(definitionJson);
        // An unreadable older definition cannot contribute columns. Flatten with the verified owner's stored map.
        return submitted?.RootElement is not { ValueKind: JsonValueKind.Object } definition ||
               HasColumns(flatteningMapJson, FormDefinitionFlattener.Flatten(definition, _limits));
    }

    internal static JsonDocument? ReadHistoricalDefinition(string json)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether a persisted flattening map already has a column with the key of every one in <paramref name="columns"/>.</summary>
    public static bool HasColumns(string flatteningMapJson, IReadOnlyList<FormSchemaColumn> columns)
    {
        var published = FormSchemaFlatteningMap.FromJson(flatteningMapJson);
        return published.HasColumnsFor(ChoiceCommentAliases.Assign(columns, published));
    }

    /// <summary>The columns the definition compiles to, before any merge.</summary>
    public IReadOnlyList<FormSchemaColumn> Columns(string definitionJson)
    {
        using var definition = JsonDocument.Parse(definitionJson);
        return FormDefinitionFlattener.Flatten(definition.RootElement, _limits);
    }

    public MergedFormSchema CompileFromPersistedSchema(string definitionJson, string? existingFlatteningMapJson = null)
    {
        return CompilePersisted(definitionJson, existingFlatteningMapJson).FlatteningMap;
    }
}

/// <summary>A schema's stored flattening map and codebook, as JSON.</summary>
internal sealed record PersistedSchemaJson(string FlatteningMap, string Codebook);

/// <summary>A compiled schema: what is stored, and what the compile derived from it.</summary>
/// <param name="FlatteningMapJson">The flattening map, as JSON.</param>
/// <param name="CodebookJson">The codebook, as JSON.</param>
/// <param name="LocalesJson">The schema's locales, as JSON.</param>
/// <param name="FlatteningMap">The flattening map.</param>
/// <param name="SearchableColumns">
/// The columns the search copy may hold, in schema order, each marked whether the compile may choose it on its own.
/// </param>
internal sealed record FormSchemaCompileResult(
    string FlatteningMapJson,
    string CodebookJson,
    string LocalesJson,
    MergedFormSchema FlatteningMap,
    IReadOnlyList<SearchableColumn> SearchableColumns);
