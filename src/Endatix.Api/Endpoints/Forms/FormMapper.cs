using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Forms;

namespace Endatix.Api.Endpoints.Forms;

/// <summary>
/// Mapper from a form entity to a form API model.
/// </summary>
public static class FormMapper
{
    /// <summary>
    /// Maps a form entity to a form API model.
    /// </summary>
    /// <typeparam name="T">The type of the form API model, which inherits FormModel.</typeparam>
    /// <param name="form">The form entity.</param>
    /// <returns>The mapped form API model.</returns>
    public static T Map<T>(Form form) where T : FormModel, new() => MapWithSelection<T>(form, form.ActiveDefinition?.Id);

    /// <summary>Maps materialized form entities. Use a projection for reads without the selected definition.</summary>
    public static IEnumerable<T> Map<T>(IEnumerable<Form> forms) where T : FormModel, new() =>
        forms.Select(Map<T>).ToList();

    internal static Result<T> MapEdit<T>(Result<Form> result) where T : FormModel, new() =>
        result.Map(form => result is FormMetadataEditResult edit ? MapWithSelection<T>(form, edit.OwnedActiveDefinitionId) : Map<T>(form));

    private static T MapWithSelection<T>(Form form, long? ownedActiveDefinitionId) where T : FormModel, new() => new T
    {
        Id = form.Id.ToString(),
        Name = form.Name,
        Description = form.Description,
        IsEnabled = form.IsEnabled,
        IsPublic = form.IsPublic,
        LimitOnePerUser = form.LimitOnePerUser,
        SubmissionTokenExpiryHours = form.SubmissionTokenExpiryHours,
        Metadata = form.Metadata,
        ThemeId = form.ThemeId?.ToString(),
        ActiveDefinitionId = ownedActiveDefinitionId?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        CreatedAt = form.CreatedAt,
        ModifiedAt = form.ModifiedAt,
        FolderId = form.FolderId?.ToString(),
#pragma warning disable CS0618 // Keep populating obsolete WebHookSettingsJson so existing HTTP clients still receive the string field.
        WebHookSettingsJson = form.WebHookSettingsJson,
#pragma warning restore CS0618
        WebHookSettings = ParseJsonString(form.WebHookSettingsJson)
    };

    /// <summary>
    /// Parses a JSON string to a JsonElement, returning null if the string is empty or invalid.
    /// </summary>
    internal static JsonElement? ParseJsonString(string? jsonString)
    {
        if (string.IsNullOrWhiteSpace(jsonString))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<JsonElement>(jsonString);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public static class FormMapperExtensions
{
    /// <summary>
    /// Extension method to expose the consumption of the <see cref="FormMapper.Map{T}(Form)"/> method.
    /// </summary>
    /// <param name="forms">The collection of form entities.</param>
    /// <returns>A collection of mapped form API models.</returns>
    public static IEnumerable<FormModel> ToFormModelList(this IEnumerable<Form> forms)
    {
        return forms.Select(FormMapper.Map<FormModel>);
    }

    public static IEnumerable<FormModel> ToFormModelList(this IEnumerable<FormDto> forms)
    {
        return forms.Select(formDto => formDto.ToFormModel(includeWebHookSettings: false));
    }

    /// <summary>Maps the common form fields used outside the publication-aware read endpoints.</summary>
    public static FormModel ToFormModel(this FormDto formDto, bool includeWebHookSettings = true) =>
        MapFormDto<FormModel>(formDto, includeWebHookSettings);

    internal static FormModel ToFormReadModel(this FormDto dto, bool includeWebHookSettings)
    {
        var model = MapFormDto<FormReadModel>(dto, includeWebHookSettings);
        model.ActiveNumber = dto.ActiveNumber;
        model.PublishedAt = dto.PublishedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;
        model.PublishedBy = dto.PublishedBy?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        model.HasUnpublishedChanges = dto.HasUnpublishedChanges;
        return model;
    }

    private static T MapFormDto<T>(FormDto formDto, bool includeWebHookSettings) where T : FormModel, new()
    {
        var model = MapDetails<T>(formDto);
#pragma warning disable CS0618 // Preserve the obsolete wire field alongside the parsed settings.
        model.WebHookSettingsJson = formDto.WebHookSettingsJson;
#pragma warning restore CS0618
        model.WebHookSettings = includeWebHookSettings ? FormMapper.ParseJsonString(formDto.WebHookSettingsJson) : null;
        return model;
    }

    private static T MapDetails<T>(FormDto formDto) where T : FormModel, new() => new()
    {
        Id = formDto.Id,
        Name = formDto.Name,
        Description = formDto.Description,
        IsEnabled = formDto.IsEnabled,
        IsPublic = formDto.IsPublic,
        LimitOnePerUser = formDto.LimitOnePerUser,
        SubmissionTokenExpiryHours = formDto.SubmissionTokenExpiryHours,
        Metadata = formDto.Metadata,
        ThemeId = formDto.ThemeId,
        ActiveDefinitionId = formDto.ActiveDefinitionId,
        CreatedAt = formDto.CreatedAt,
        ModifiedAt = formDto.ModifiedAt,
        SubmissionsCount = formDto.SubmissionsCount,
        FolderId = formDto.FolderId
    };
}
