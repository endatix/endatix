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
    IMediator mediator) : ICommandHandler<UpdateActiveFormDefinitionCommand, Result<FormDefinition>>
{
    public async Task<Result<FormDefinition>> Handle(UpdateActiveFormDefinitionCommand request, CancellationToken cancellationToken)
    {
        var spec = new ActiveFormDefinitionByFormIdSpec(request.FormId);
        var formWithActiveDefinition = await formRepository.SingleOrDefaultAsync(spec, cancellationToken);
        var activeDefinition = formWithActiveDefinition?.ActiveDefinition;
        if (formWithActiveDefinition == null || activeDefinition == null)
        {
            return Result.NotFound("Active form definition not found.");
        }

        if (activeDefinition.IsPublishedVersion)
        {
            return Result.Conflict(FormDefinition.PUBLISHED_VERSION_IS_READ_ONLY);
        }

        formWithActiveDefinition.UpdateActiveDefinitionSchema(request.JsonData, request.IsDraft);

        await formRepository.UpdateAsync(formWithActiveDefinition, cancellationToken);
        await mediator.Publish(new FormDefinitionChangedEvent(request.FormId), cancellationToken);

        return Result.Success(activeDefinition);
    }
}
