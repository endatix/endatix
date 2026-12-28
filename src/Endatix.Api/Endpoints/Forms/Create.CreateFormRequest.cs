using System.Text.Json;

namespace Endatix.Api.Endpoints.Forms;

/// <summary>
/// Request model for creating a form with an active form definition.
/// </summary>
public class CreateFormRequest
{
    /// <summary>
    /// The name of the form.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// The description of the form.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Whether the form takes responses once it is published. A new form takes none before its first publish.
    /// </summary>
    public bool? IsEnabled { get; set; }

    /// <summary>
    /// Indicates if one response per user is enforced.
    /// </summary>
    public bool? LimitOnePerUser { get; set; }

    /// <summary>
    /// Optional per-form submission resume-token TTL in hours. Null inherits the tenant default.
    /// </summary>
    public int? SubmissionTokenExpiryHours { get; set; }

    /// <summary>
    /// Additional form-level metadata as raw JSON string.
    /// </summary>
    public string? Metadata { get; set; }

    /// <summary>
    /// The JSON data of the active form definition as a string.
    /// </summary>
#pragma warning disable S1133 // Kept obsolete for callers-only / tombstone policy (Loop A #1472); removal is a separate decision.
    [Obsolete("Use FormDefinitionSchema instead.")]
#pragma warning restore S1133
    public string? FormDefinitionJsonData { get; set; }

    /// <summary>
    /// The active form definition schema as a JSON object.
    /// </summary>
    public JsonElement? FormDefinitionSchema { get; set; }

    /// <summary>
    /// The JSON data containing webhook configuration settings for this form as a string.
    /// </summary>
#pragma warning disable S1133 // Kept obsolete for callers-only / tombstone policy (Loop A #1472); removal is a separate decision.
    [Obsolete("Use WebHookSettings instead.")]
#pragma warning restore S1133
    public string? WebHookSettingsJson { get; set; }

    /// <summary>
    /// The webhook configuration settings as a JSON object.
    /// </summary>
    public JsonElement? WebHookSettings { get; set; }

    /// <summary>
    /// Optional folder id.
    /// </summary>
    public string? FolderId { get; set; }
}
