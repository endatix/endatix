namespace Endatix.Core.UseCases.Forms;

/// <summary>
/// DTO for Endatix.Core.Entities.Form class, including form statistics.
/// </summary>
public record FormDto
{
    /// <summary>The live definition's ordinal, including unnumbered legacy history; null before the first version or
    /// while <see cref="PublicationState"/> asks for reconciliation.</summary>
    public int? ActiveNumber { get; init; }
    /// <summary>The live definition's creation time.</summary>
    public DateTime? PublishedAt { get; init; }
    /// <summary>The local user recorded on the live definition, when known.</summary>
    public long? PublishedBy { get; init; }
    /// <summary>Whether the persisted draft differs from the live or initial document.</summary>
    public bool HasUnpublishedChanges { get; init; }
    /// <summary>Null, or <see cref="FormPublicationStates.NEEDS_RECONCILIATION"/> when the form's published version
    /// numbers conflict and no live number can be shown.</summary>
    public string? PublicationState { get; init; }

    /// <summary>
    /// Unique identifier for the form.
    /// </summary>
    public string? Id { get; init; }

    /// <summary>
    /// The name of the form.
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// Optional description of the form.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// Indicates if the form is currently enabled.
    /// </summary>
    public bool IsEnabled { get; init; }

    /// <summary>
    /// Indicates if the form is publicly accessible.
    /// </summary>
    public bool IsPublic { get; init; }

    /// <summary>
    /// Indicates if one response per user is enforced.
    /// </summary>
    public bool LimitOnePerUser { get; init; }

    /// <summary>
    /// Optional per-form submission resume-token TTL in hours. Null inherits tenant default.
    /// </summary>
    public int? SubmissionTokenExpiryHours { get; init; }

    /// <summary>
    /// Additional form-level metadata as raw JSON string.
    /// </summary>
    public string? Metadata { get; init; }

    /// <summary>
    /// The ID of the theme associated with the form.
    /// </summary>
    public string? ThemeId { get; init; }

    /// <summary>
    /// The ID of the active form definition.
    /// </summary>
    public string? ActiveDefinitionId { get; init; }

    /// <summary>
    /// Timestamp when the form was created.
    /// </summary>
    public DateTime CreatedAt { get; init; }

    /// <summary>
    /// Timestamp when the form was last modified, if applicable.
    /// </summary>
    public DateTime? ModifiedAt { get; init; }

    /// <summary>
    /// The total number of submissions for the form
    /// </summary>
    public int? SubmissionsCount { get; init; }

    /// <summary>
    /// The JSON data containing webhook configuration settings for this form.
    /// </summary>
    public string? WebHookSettingsJson { get; init; }

    /// <summary>
    /// Optional folder id for organization.
    /// </summary>
    public string? FolderId { get; init; }
}

/// <summary>Values of <see cref="FormDto.PublicationState"/>.</summary>
public static class FormPublicationStates
{
    /// <summary>The form's published version numbers conflict; an operator must reconcile them.</summary>
    public const string NEEDS_RECONCILIATION = "needs_reconciliation";
}
