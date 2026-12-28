namespace Endatix.Core.Versioning;

/// <summary>How a <see cref="IContentVersion"/> was made. Stored values: they must not change.</summary>
internal static class ContentVersionSources
{
    /// <summary>The longest source value a column must hold, with room for later sources such as an agent publish.</summary>
    public const int MAX_LENGTH = 32;

    /// <summary>A new form's first version, its active one from the start but never published. Publishing it clears the mark.</summary>
    public const string CREATE = "create";

    /// <summary>
    /// Seeded as sample data, so it counts as published but not as anybody's work. Only an untouched sample has it: once
    /// a person changes the form and that version is live, the form is the organization's own.
    /// </summary>
    public const string SAMPLE = "sample";

    /// <summary>New content was published.</summary>
    public const string PUBLISH = "publish";

    /// <summary>An earlier version was published again, as a copy.</summary>
    public const string RESTORE = "restore";

    /// <summary>The custom content was turned off, so the default applies again (for branding, the deployment brand). A
    /// restore of a reset is a reset too, with the number it copies.</summary>
    public const string RESET = "reset";
}
