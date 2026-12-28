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
        if (formWithActiveDefinition?.ActiveDefinition is not { } activeDefinition)
        {
            return Result.NotFound("Active form definition not found.");
        }

        if (await ShouldCreateNewFormDefinitionAsync(activeDefinition, request))
        {
            activeDefinition = AddVersion(formWithActiveDefinition, activeDefinition, request);
        }
        else if (activeDefinition.IsPublishedVersion)
        {
            // Published versions are insert-only: a change that would rewrite one in place is refused, and a request
            // that changes nothing succeeds without a write.
            return LeavesUnchanged(activeDefinition, request)
                ? Result.Success(activeDefinition)
                : Result.Conflict(FormDefinition.PUBLISHED_VERSION_IS_READ_ONLY);
        }
        else
        {
            formWithActiveDefinition.UpdateActiveDefinitionSchema(request.JsonData, request.IsDraft);
        }

        return await formsRepository.TryUpdateAsync(formWithActiveDefinition, cancellationToken).ThenAsync(() => mediator.Publish(new FormDefinitionChangedEvent(request.FormId), cancellationToken), Result.Success(activeDefinition));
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
        return request.JsonData is not null && formDefinition.JsonData != request.JsonData &&
            await FormDefinitionHasSubmissions(formDefinition.Id);
    }

    private static bool LeavesUnchanged(FormDefinition formDefinition, PartialUpdateActiveFormDefinitionCommand request) =>
        (request.JsonData is null || request.JsonData == formDefinition.JsonData) &&
        (request.IsDraft is null || request.IsDraft == formDefinition.IsDraft);

    private static FormDefinition AddVersion(Form form, FormDefinition live, PartialUpdateActiveFormDefinitionCommand request)
    {
        // An edit that does not say whether it is a draft must not publish a form for the first time. The new version
        // is still the form's active one, as an edit in place would be, so the next read returns the edit.
        var staysNeverPublished = request.IsDraft is null && live.HasNeverBeenPublished;
        var newFormDefinition = staysNeverPublished
            ? FormDefinition.NeverPublished(form.TenantId, request.JsonData)
            : new FormDefinition(form.TenantId, request.IsDraft ?? false, request.JsonData);
        form.AddFormDefinition(newFormDefinition);
        if (staysNeverPublished || !newFormDefinition.IsDraft)
        {
            form.SetActiveFormDefinition(newFormDefinition);
        }
        return newFormDefinition;
    }
}
