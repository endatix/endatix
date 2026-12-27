using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.FormDefinitions;

/// <summary>
/// A definition write that publishes needs <see cref="Actions.Forms.Publish"/>, as the publications endpoint does.
/// </summary>
internal static class PublishPermission
{
    /// <summary>Succeeds when the write does not publish, or when the caller may publish.</summary>
    public static async Task<Result> ValidatePublishAsync(
        this ICurrentUserAuthorizationService authorizationService,
        bool publishes,
        CancellationToken cancellationToken) =>
        publishes ? await authorizationService.ValidateAccessAsync(Actions.Forms.Publish, cancellationToken) : Result.Success();

    /// <summary>Whether a write in place to a version found by its id publishes.</summary>
    public static async Task<bool> IsPublishedByAsync(
        this IFormsRepository formsRepository,
        FormDefinition definition,
        bool? isDraft,
        string? jsonData,
        CancellationToken cancellationToken)
    {
        // Only a draft's answer depends on being live, so a published version needs no read of the form.
        var isLive = definition.IsDraft
            && (await formsRepository.GetByIdAsync(definition.FormId, cancellationToken))?.ActiveDefinitionId == definition.Id;
        return definition.IsPublishedBy(isLive, isDraft, jsonData);
    }
}
