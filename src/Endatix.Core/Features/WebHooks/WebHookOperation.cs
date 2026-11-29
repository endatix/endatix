using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Entities;

namespace Endatix.Core.Features.WebHooks;

/// <summary>
/// Represents a WebHook operation that can be performed on an entity.
/// </summary>
public record WebHookOperation
{
    /// <summary>
    /// A static instance of WebHookOperation representing a form creation.
    /// </summary>
    public static readonly WebHookOperation FormCreated = new("form_created", nameof(Form), ActionName.Created);

    /// <summary>
    /// A static instance of WebHookOperation representing a form update.
    /// </summary>
    public static readonly WebHookOperation FormUpdated = new("form_updated", nameof(Form), ActionName.Updated);

    /// <summary>
    /// A static instance of WebHookOperation representing a form enabled state change.
    /// </summary>
    public static readonly WebHookOperation FormEnabledStateChanged = new("form_enabled_state_changed", nameof(Form), ActionName.Updated);

    /// <summary>
    /// A static instance of WebHookOperation representing a submission set as completed.
    /// </summary>
    public static readonly WebHookOperation SubmissionCompleted = new("submission_completed", nameof(Submission), ActionName.Updated);

    /// <summary>
    /// A submission ended in a closed-phase outcome, e.g. a screen-out. Delivers the <c>submission.closed</c> event.
    /// </summary>
    public static readonly WebHookOperation SubmissionClosed = new("submission_closed", nameof(Submission), ActionName.Updated);

    /// <summary>Retired: nothing delivers it.</summary>
#pragma warning disable S1133 // Kept obsolete for callers-only / tombstone policy (Loop A #1472); removal is a separate decision.
    [Obsolete("Retired: use WebHookOperation.SubmissionClosed.", error: true)]
#pragma warning restore S1133
    public static readonly WebHookOperation SubmissionCollectionStatusChanged = new("submission_collection_status_changed", nameof(Submission), ActionName.Updated);

    /// <summary>
    /// A static instance of WebHookOperation representing a form deletion.
    /// </summary>
    public static readonly WebHookOperation FormDeleted = new("form_deleted", nameof(Form), ActionName.Deleted);

    /// <summary>Deliverable operations by stored subscription name. Existing settings match names in any casing.</summary>
    [Experimental("ENDATIX0010")]
    public static IReadOnlyDictionary<string, WebHookOperation> BySettingsKey { get; } =
        new Dictionary<string, WebHookOperation>
        {
            [nameof(FormCreated)] = FormCreated,
            [nameof(FormUpdated)] = FormUpdated,
            [nameof(FormEnabledStateChanged)] = FormEnabledStateChanged,
            [nameof(SubmissionCompleted)] = SubmissionCompleted,
            [nameof(SubmissionClosed)] = SubmissionClosed,
            [nameof(FormDeleted)] = FormDeleted
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the WebHookOperation record.
    /// </summary>
    /// <param name="eventName">The name of the WebHook event.</param>
    /// <param name="entity">The entity on which the WebHook operation is performed.</param>
    /// <param name="action">The action performed on the entity.</param>
    private WebHookOperation(string eventName, string entity, ActionName action)
    {
        EventName = eventName;
        Entity = entity;
        Action = action;
    }

    /// <summary>
    /// Gets the name of the WebHook event.
    /// </summary>
    public string EventName { get; init; }

    /// <summary>
    /// Gets the entity on which the WebHook operation is performed.
    /// </summary>
    public string Entity { get; init; }

    /// <summary>
    /// Gets the action performed on the entity.
    /// </summary>
    public ActionName Action { get; init; }
}
