using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using MediatR;

namespace Endatix.Core.UseCases.FormDefinitions.PartialUpdateActive;

public class PartialUpdateActiveFormDefinitionHandler(
    IFormsRepository formsRepository,
    IRepository<Submission> submissionsRepository,
    IMediator mediator) : ICommandHandler<PartialUpdateActiveFormDefinitionCommand, Result<FormDefinition>>
{
    public async Task<Result<FormDefinition>> Handle(PartialUpdateActiveFormDefinitionCommand request, CancellationToken cancellationToken)
    {
        var spec = new ActiveFormDefinitionByFormIdSpec(request.FormId);
        var formWithActiveDefinition = await formsRepository.SingleOrDefaultAsync(spec, cancellationToken);
        if (formWithActiveDefinition?.ActiveDefinition is not { IsPublishedVersion: false } activeDefinition)
        {
            return Refusal(formWithActiveDefinition?.ActiveDefinition);
        }

        if (await ShouldCreateNewFormDefinitionAsync(activeDefinition, request))
        {
            var newFormDefinition = new FormDefinition(
                formWithActiveDefinition.TenantId,
                request.IsDraft ?? false,
                request.JsonData);
            formWithActiveDefinition.AddFormDefinition(newFormDefinition);

            if (!newFormDefinition.IsDraft)
            {
                formWithActiveDefinition.SetActiveFormDefinition(newFormDefinition);
            }

            activeDefinition = newFormDefinition;
        }
        else
        {
            formWithActiveDefinition.UpdateActiveDefinitionSchema(request.JsonData, request.IsDraft);
        }

        await formsRepository.UpdateAsync(formWithActiveDefinition, cancellationToken);
        await mediator.Publish(new FormDefinitionChangedEvent(request.FormId), cancellationToken);

        return Result.Success(activeDefinition);
    }

    private async Task<bool> FormDefinitionHasSubmissions(long definitionId)
    {
        var spec = new SubmissionsTotalCountByFormDefinitionIdSpec(definitionId);
        return await submissionsRepository.AnyAsync(spec);
    }

    private async Task<bool> ShouldCreateNewFormDefinitionAsync(
        FormDefinition formDefinition,
        PartialUpdateActiveFormDefinitionCommand request)
    {
        return formDefinition.JsonData != request.JsonData && await FormDefinitionHasSubmissions(formDefinition.Id);
    }

    private static Result<FormDefinition> Refusal(FormDefinition? activeDefinition) => activeDefinition is null
        ? Result.NotFound("Active form definition not found.")
        : Result.Conflict(FormDefinition.PUBLISHED_VERSION_IS_READ_ONLY);
}
