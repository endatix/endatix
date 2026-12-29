namespace Endatix.Core.UseCases.Forms;

/// <summary>
/// DTO for Endatix.Core.Entities.Form class, including form statistics.
/// </summary>
public record FormDto
{
    /// <summary>The live definition's number: its stored number, or the form's next one. Null until the first publish.</summary>
    public int? ActiveNumber { get; init; }
    /// <summary>The live definition's creation time. The form reads leave it null until the first publish; see
    /// <see cref="Specifications.NeverPublishedSpec"/>.</summary>
    public DateTime? PublishedAt { get; init; }
    /// <summary>The local user recorded on the live definition, when known. Null whenever <see cref="PublishedAt"/> is.</summary>
    public long? PublishedBy { get; init; }
    /// <summary>The publisher's display name, or their email without one. Set by the read of one form; null when the
    /// publisher is not known or is not in the form's organization.</summary>
    public string? PublishedByName { get; init; }
    /// <summary>Whether the persisted draft differs from the live or initial document.</summary>
    public bool HasUnpublishedChanges { get; init; }
    /// <summary>When the draft was last edited or discarded; null without a stored draft. The system's snapshot of an idle draft does not count.</summary>
    public DateTime? DraftModifiedAt { get; init; }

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
