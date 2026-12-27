using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using MediatR;

namespace Endatix.Core.UseCases.FormDefinitions.UpdateActive;

public class UpdateActiveFormDefinitionHandler(
    IFormsRepository formRepository,
    ICurrentUserAuthorizationService authorizationService,
    IMediator mediator) : ICommandHandler<UpdateActiveFormDefinitionCommand, Result<FormDefinition>>
{
    public async Task<Result<FormDefinition>> Handle(UpdateActiveFormDefinitionCommand request, CancellationToken cancellationToken)
    {
        var spec = new ActiveFormDefinitionByFormIdSpec(request.FormId);
        var formWithActiveDefinition = await formRepository.SingleOrDefaultAsync(spec, cancellationToken);
        if (formWithActiveDefinition?.ActiveDefinition is not { IsPublishedVersion: false } activeDefinition)
        {
            return formWithActiveDefinition?.ActiveDefinition is null
                ? Result.NotFound("Active form definition not found.")
                : Result.Conflict(FormDefinition.PUBLISHED_VERSION_IS_READ_ONLY);
        }

        var publishes = activeDefinition.IsPublishedBy(isLive: true, request.IsDraft, request.JsonData);
        var access = await authorizationService.ValidatePublishAsync(publishes, cancellationToken);
        if (!access.IsSuccess)
        {
            return access;
        }

        formWithActiveDefinition.UpdateActiveDefinitionSchema(request.JsonData, request.IsDraft);

        return await formRepository.TryUpdateAsync(formWithActiveDefinition, cancellationToken).ThenAsync(() => mediator.Publish(new FormDefinitionChangedEvent(request.FormId), cancellationToken), Result.Success(activeDefinition));
    }
}
