using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;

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

    /// <summary>
    /// Whether this version counts as published: it is not a draft, it is the live one of a form that was published,
    /// or it is an earlier one that a response started on.
    /// </summary>
    public static async Task<bool> CountsAsPublishedAsync(
        this FormDefinition definition,
        IFormsRepository formsRepository,
        IRepository<Submission> submissionsRepository,
        CancellationToken cancellationToken)
    {
        if (!definition.IsDraft)
        {
            return true;
        }

        var form = await formsRepository.GetByIdAsync(definition.FormId, cancellationToken);
        if (form?.ActiveDefinitionId == definition.Id)
        {
            return !definition.HasNeverBeenPublished;
        }

        // Responses start only on the live version, so a new draft has none. A version that has them was live once and was
        // replaced. Its own mark cannot tell whether the form was published since, so it counts as published either way.
        return await submissionsRepository.AnyAsync(new SubmissionsTotalCountByFormDefinitionIdSpec(definition.Id), cancellationToken);
    }
}
