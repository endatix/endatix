namespace Endatix.Api.Endpoints.Forms;

/// <summary>
/// Response model for creating a form.
/// </summary>
public class CreateFormResponse : FormModel
{
    /// <summary>The saved draft version to use for the first conditional edit or publication.</summary>
    public long DraftVersion { get; init; } = Endatix.Core.Entities.FormDraft.INITIAL_VERSION;
}
