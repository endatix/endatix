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

    /// <summary>Whether respondents get this version: it is the form's live one, or a response started on it.</summary>
    public static async Task<bool> IsServedAsync(
        this FormDefinition definition,
        IFormsRepository formsRepository,
        IRepository<Submission> submissionsRepository,
        CancellationToken cancellationToken)
    {
        // A version that is not a draft counts as published either way, so it needs no read. Responses start only on
        // the live version, so a new draft beside it has none.
        return !definition.IsDraft
            || (await formsRepository.GetByIdAsync(definition.FormId, cancellationToken))?.ActiveDefinitionId == definition.Id
            || await submissionsRepository.AnyAsync(new SubmissionsTotalCountByFormDefinitionIdSpec(definition.Id), cancellationToken);
    }
}
