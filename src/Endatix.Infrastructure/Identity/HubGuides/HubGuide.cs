namespace Endatix.Infrastructure.Identity.HubGuides;

/// <summary>
/// What the Hub remembers about one person. No row means a new person: the migration that added the table wrote one for
/// everyone who already had an account, so no date is ever compared.
/// </summary>
internal sealed class HubGuide
{
    /// <summary>The account the record belongs to.</summary>
    public long UserId { get; init; }

    /// <summary>The newest tour edition seen; 0 for someone who used the Hub before the first one.</summary>
    public int? SeenEdition { get; init; }

    /// <summary>Whether the person put the "Get started" checklist away.</summary>
    public bool ChecklistDismissed { get; init; }
}
