namespace Endatix.Api.Endpoints.Forms;

/// <summary>
/// Request model for updating a form.
/// </summary>
public class UpdateFormRequest
{
    /// <summary>
    /// The ID of the form.
    /// </summary>
    public long FormId { get; set; }

    /// <summary>
    /// The name of the form.
    /// </summary>
    public string? Name { get; set; }

    /// <summary>
    /// The description of the form.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Indicates if the form is enabled.
    /// </summary>
    public bool? IsEnabled { get; set; }

    /// <summary>
    /// Indicates if one response per user is enforced.
    /// </summary>
    public bool? LimitOnePerUser { get; set; }

    /// <summary>
    /// Optional per-form submission resume-token TTL in hours.
    /// </summary>
    public int? SubmissionTokenExpiryHours { get; set; }

    /// <summary>
    /// When true, clears the form override so token TTL inherits the tenant default.
    /// </summary>
    public bool ClearSubmissionTokenExpiryHours { get; set; }

    /// <summary>
    /// Additional form-level metadata as raw JSON string.
    /// </summary>
    public string? Metadata { get; set; }

    /// <summary>
    /// The JSON data containing webhook configuration settings for this form.
    /// </summary>
    public string? WebHookSettingsJson
    {
        get;
        set { HasWebHookSettings = true; field = value; }
    }
    internal bool HasWebHookSettings { get; private set; }

    /// <summary>
    /// Optional folder id (omit to leave unchanged only if client sends full resource; use partial update for explicit clear).
    /// </summary>
    public string? FolderId { get; set; }
}
