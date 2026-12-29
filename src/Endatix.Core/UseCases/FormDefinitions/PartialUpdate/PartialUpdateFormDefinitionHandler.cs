using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using MediatR;

namespace Endatix.Core.UseCases.FormDefinitions.PartialUpdate;

/// <summary>
/// Updates one definition of a form by id, then publishes <see cref="FormDefinitionChangedEvent"/>.
/// </summary>
/// <param name="repository">The form definitions.</param>
/// <param name="formsRepository">Tells whether the definition is the form's live one.</param>
/// <param name="submissionsRepository">Tells whether a response started on the definition.</param>
/// <param name="authorizationService">Checks the publish permission of a write that publishes.</param>
/// <param name="mediator">Publishes the in-process change notification.</param>
public class PartialUpdateFormDefinitionHandler(
    IRepository<FormDefinition> repository,
    IFormsRepository formsRepository,
    IRepository<Submission> submissionsRepository,
    ICurrentUserAuthorizationService authorizationService,
    IMediator mediator) : ICommandHandler<PartialUpdateFormDefinitionCommand, Result<FormDefinition>>
{
    public async Task<Result<FormDefinition>> Handle(PartialUpdateFormDefinitionCommand request, CancellationToken cancellationToken)
    {
        var formDefinition = await repository.GetByIdAsync(request.DefinitionId, cancellationToken);
        if (formDefinition == null || formDefinition.FormId != request.FormId)
        {
            return Result.NotFound("Form definition not found.");
        }

        if (formDefinition.IsPublishedVersion)
        {
            return Result.Conflict(FormDefinition.PUBLISHED_VERSION_IS_READ_ONLY);
        }

        var isPublished = await formDefinition.CountsAsPublishedAsync(formsRepository, submissionsRepository, cancellationToken);
        var publishes = formDefinition.IsPublishedBy(isPublished, request.IsDraft, request.JsonData);
        var access = await authorizationService.ValidatePublishAsync(publishes, cancellationToken);
        if (!access.IsSuccess)
        {
            return access;
        }

        formDefinition.UpdateSchema(request.JsonData);
        formDefinition.UpdateDraftStatus(request.IsDraft);

        return await repository.TryUpdateAsync(formDefinition, cancellationToken).ThenAsync(
            () => mediator.Publish(new FormDefinitionChangedEvent(request.FormId), cancellationToken),
            Result.Success(formDefinition));
    }
}
