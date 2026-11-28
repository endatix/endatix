using System.Runtime.CompilerServices;
using Endatix.Core.Abstractions.Exporting;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Modules.Reporting.Contracts.Export;
using Endatix.Modules.Reporting.Data;
using FormSchemaEntity = Endatix.Modules.Reporting.Domain.FormSchema;

namespace Endatix.Modules.Reporting.Features.Export.Integrations.Crunch.Shoji;

/// <summary>
/// Crunch.io Shoji codebook export — projects neutral FormSchema artifacts to Shoji JSON.
/// </summary>
internal sealed class ShojiCodebookExportDataSource(
    ExportSchemas exportSchemas,
    IFormsRepository formsRepository,
    ExportFormatSettingsParser exportFormatSettingsParser,
    IColumnAliasTransformerRegistry? aliases = null) : IExportDataSource
{
    private const string DefaultDatasetName = "Form export";
    private const string PreparedSchemaKey = "ReportingPreparedShojiSchema";

    internal static IReadOnlyList<ExportCapability> Capabilities { get; } =
    [
        new(
            ExportTarget.Codebook,
            ExportDeliveryFormat.Json,
            ExportProfile.Shoji,
            WireKey: "codebook-shoji",
            Label: "Codebook (Shoji)",
            ItemTypeName: typeof(DynamicExportRow).FullName!,
            Description: "Shoji produces Crunch-compatible codebook JSON.",
            AllowedFilters: ExportRequestFilterSets.ShojiCodebook),
    ];

    public bool Matches(ExportDataSourceRequest request) =>
        request.ExportFormatId.HasValue &&
        string.IsNullOrWhiteSpace(request.SqlFunctionName) &&
        Capabilities.Any(capability =>
            string.Equals(capability.WireKey, request.Format, StringComparison.OrdinalIgnoreCase) &&
            capability.ItemTypeName == request.ItemType.FullName);

    public async Task<Result<ExportOptions>> PrepareOptionsAsync(
        ExportDataSourceContext context,
        CancellationToken cancellationToken)
    {
        var schema = await exportSchemas.GetAsync(
            context.TenantId,
            context.FormId,
            cancellationToken);
        if (schema is null)
        {
            return ReportingExportSchemaHelper.MissingSchemaResult<ExportOptions>();
        }

        if (!ReportingExportSchemaHelper.HasValidSchemaArtifacts(schema))
        {
            return ReportingExportSchemaHelper.InvalidSchemaArtifactsResult<ExportOptions>();
        }

        var settings = ResolveSettings(context.Options);
        var requestLocale = ReportingExportSchemaHelper.ResolveLocaleOrDefault(settings.Locale);
        if (!ReportingExportSchemaHelper.IsLocaleAllowed(schema.Locales, requestLocale))
        {
            return ReportingExportSchemaHelper.InvalidLocaleResult<ExportOptions>(
                schema.Locales,
                requestLocale);
        }

        (context.Options.Metadata ??= new Dictionary<string, object>())[SubmissionExportMetadataKeys.ResolvedFormatSettings] =
            settings with { Locale = requestLocale };
        context.Options.Metadata[PreparedSchemaKey] = schema.FlatteningMap;
        return await PrepareCodebookAsync(schema, context.Options, cancellationToken);
    }

    private async Task<Result<ExportOptions>> PrepareCodebookAsync(FormSchemaEntity schema, ExportOptions options, CancellationToken ct)
    {
        await exportSchemas.PrepareCodebookAsync(schema, options, ct);
        var book = await exportSchemas.PreparedCodebookAsync(schema, options, ct);
        var settings = ResolveSettings(options);
        var request = ExportNameRequest.ForDownload(ExportSchemas.WithCodebook(schema, book), (Capabilities[0].WireKey, settings), aliases);
        var collisions = ExportNameCollisions.Find(request);
        return collisions.Count > 0 ? ExportNameCollisions.Refusal<ExportOptions>(collisions) : Result.Success(options);
    }

    public async IAsyncEnumerable<IExportItem> StreamAsync(
        ExportDataSourceContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var schema = await exportSchemas.GetAsync(
            context.TenantId,
            context.FormId,
            cancellationToken);
        if (schema is null)
        {
            yield break;
        }

        var settings = ResolveSettings(context.Options);
        var requestLocale = ReportingExportSchemaHelper.ResolveLocaleOrDefault(settings.Locale);
        var (datasetName, datasetDescription) = await ResolveDatasetMetadataAsync(
            context.FormId, requestLocale, cancellationToken);
        var flatteningMap = PreparedFlatteningMap(context, schema);
        var codebookJson = ShojiCodebookGenerator.Generate(
            flatteningMap,
            await exportSchemas.PreparedCodebookAsync(schema, context.Options, cancellationToken),
            settings.KeySeparator, requestLocale, datasetName, datasetDescription);
        yield return new DynamicExportRow { Data = codebookJson };
    }

    // The flattening map captured during PrepareOptionsAsync, so the map and codebook come from one read.
    private static string PreparedFlatteningMap(ExportDataSourceContext context, FormSchemaEntity schema) =>
        context.Options.Metadata?.TryGetValue(PreparedSchemaKey, out var map) == true
            ? map as string ?? schema.FlatteningMap
            : schema.FlatteningMap;

    private async Task<(string? DatasetName, string DatasetDescription)> ResolveDatasetMetadataAsync(
        long formId,
        string locale,
        CancellationToken cancellationToken)
    {
        var form = await formsRepository.GetByIdAsync(formId, cancellationToken);
        var datasetName = form is not null && !string.IsNullOrWhiteSpace(form.Name)
            ? form.Name.Trim()
            : null;
        var datasetDescription = form is not null && !string.IsNullOrWhiteSpace(form.Description)
            ? form.Description.Trim()
            : $"Exported shoji codebook for formID {formId}";

        if (!ReportingExportSchemaHelper.IsDefaultLocale(locale))
        {
            datasetName = ReportingExportSchemaHelper.FormatTitleWithLocale(
                datasetName ?? DefaultDatasetName,
                locale);
        }

        return (datasetName, datasetDescription);
    }

    private ExportFormatSettings ResolveSettings(ExportOptions options)
    {
        ExportFormatSettings settings;
        if (options.Metadata is not null &&
            options.Metadata.TryGetValue(SubmissionExportMetadataKeys.ResolvedFormatSettings, out var resolvedSettingsObject) &&
            resolvedSettingsObject is ExportFormatSettings resolvedSettings)
        {
            settings = resolvedSettings;
        }
        else if (options.Metadata is not null &&
            options.Metadata.TryGetValue(SubmissionExportMetadataKeys.ExecutionSettings, out var settingsObject) &&
            settingsObject is SubmissionExportExecutionSettings executionSettings)
        {
            settings = exportFormatSettingsParser.Resolve(
                executionSettings.SettingsJson,
                executionSettings.IncludeTestSubmissions,
                executionSettings.ColumnScope,
                executionSettings.Locale);
        }
        else
        {
            settings = ExportFormatSettings.Default;
        }

        return settings;
    }
}
