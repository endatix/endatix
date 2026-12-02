using System.Text.Json;
using Endatix.Core.Common;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.TenantSettings.PartialUpdate;

/// <summary>
/// Partially updates tenant-scoped settings for the current tenant.
/// </summary>
public sealed record PartialUpdateTenantSettingsCommand : ICommand<Result<TenantSettingsDto>>, Features.WebHooks.IWebHookOwnerCommand
{
    /// <inheritdoc/>
    public Features.WebHooks.WebHookOwnerEdit? WebHookEdit { get; init; }
    long? Features.WebHooks.IWebHookOwnerCommand.WebHookOwnerFormId => null;
    // Private so logging/serialization of the command cannot expose a destination or credential.
    private JsonElement? WebHookSnapshot { get; init; }

    internal bool HasUpdates => UpdatesReviewMode || WebHookSnapshot.HasValue || RequireFolderAssignment.HasValue
        || ClearSubmissionTokenExpiryHours || SubmissionTokenExpiryHours.HasValue;

    /// <summary>Validates a replacement against the host's outbound policy and freezes the exact settings checked.</summary>
    public Result<PartialUpdateTenantSettingsCommand> WithWebHookSettings(WebHookConfiguration settings, OutboundAddressPolicy policy)
    {
        var snapshot = JsonSerializer.SerializeToElement(settings);
        var error = TenantWebHookSettingsValidation.Error(snapshot, policy);
        return error is null ? this with { WebHookSnapshot = snapshot } : Result.Invalid(new ValidationError(error));
    }

    internal WebHookConfiguration? ReadWebHookSettings() => WebHookEdit is null ? WebHookSnapshot?.Deserialize<WebHookConfiguration>() : null;

    internal string? ExpiryError() => SubmissionTokenExpiryHours switch
    {
        not null when ClearSubmissionTokenExpiryHours => "ClearSubmissionTokenExpiryHours cannot be combined with SubmissionTokenExpiryHours.",
        <= 0 => "SubmissionTokenExpiryHours must be greater than 0.",
        _ => null
    };

    /// <summary>
    /// When set, updates whether forms and templates must be assigned to a folder.
    /// </summary>
    public bool? RequireFolderAssignment { get; init; }

    /// <summary>
    /// When set, updates the default submission session token TTL in hours.
    /// Ignored when <see cref="ClearSubmissionTokenExpiryHours"/> is true.
    /// </summary>
    public int? SubmissionTokenExpiryHours { get; init; }

    /// <summary>
    /// When true, clears the tenant session TTL so tokens never expire
    /// (forms without a form-level override inherit never-expire).
    /// </summary>
    public bool ClearSubmissionTokenExpiryHours { get; init; }

    /// <summary>Whether the update participates in Tenancy's review policy transaction.</summary>
    public bool UpdatesReviewMode { get; private init; }
    internal string? DraftReviewMode { get; private init; }

    /// <summary>Requests an explicit policy update (null resets the mode; omission preserves it).</summary>
    public PartialUpdateTenantSettingsCommand WithDraftReviewMode(string? mode) =>
        this with { UpdatesReviewMode = true, DraftReviewMode = mode };
}
