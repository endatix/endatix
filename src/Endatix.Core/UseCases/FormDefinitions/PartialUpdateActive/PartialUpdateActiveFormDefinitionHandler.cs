using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using MediatR;

namespace Endatix.Core.UseCases.FormDefinitions.PartialUpdateActive;

/// <summary>
/// Changes a form's live version, or adds a version when the live one has submissions, then publishes <see cref="FormDefinitionChangedEvent"/>.
/// </summary>
/// <param name="formsRepository">The forms, with their versions.</param>
/// <param name="submissionsRepository">Tells whether the live version has submissions.</param>
/// <param name="authorizationService">Checks the publish permission of a write that publishes.</param>
/// <param name="mediator">Publishes the in-process change notification.</param>
public class PartialUpdateActiveFormDefinitionHandler(
    IFormsRepository formsRepository,
    IRepository<Submission> submissionsRepository,
    ICurrentUserAuthorizationService authorizationService,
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

        var addsVersion = await ShouldCreateNewFormDefinitionAsync(activeDefinition, request);
        if (!addsVersion && activeDefinition.IsPublishedVersion)
        {
            // Published versions are insert-only: a change that would rewrite one in place is refused, and a request
            // that changes nothing succeeds without a write.
            return LeavesUnchanged(activeDefinition, request)
                ? Result.Success(activeDefinition)
                : Result.Conflict(FormDefinition.PUBLISHED_VERSION_IS_READ_ONLY);
        }

        var publishes = addsVersion
            ? AddsPublishedVersion(activeDefinition, request)
            : activeDefinition.IsPublishedBy(isPublished: !activeDefinition.HasNeverBeenPublished, request.IsDraft, request.JsonData);
        var access = await authorizationService.ValidatePublishAsync(publishes, cancellationToken);
        if (!access.IsSuccess)
        {
            return access;
        }

        if (addsVersion)
        {
            activeDefinition = AddVersion(formWithActiveDefinition, activeDefinition, request);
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

    // An edit that does not say whether it is a draft must not publish a form for the first time.
    private static bool StaysNeverPublished(FormDefinition live, PartialUpdateActiveFormDefinitionCommand request) =>
        request.IsDraft is null && live.HasNeverBeenPublished;

    private static bool AddsPublishedVersion(FormDefinition live, PartialUpdateActiveFormDefinitionCommand request) =>
        request.IsDraft is not true && !StaysNeverPublished(live, request);

    private static FormDefinition AddVersion(Form form, FormDefinition live, PartialUpdateActiveFormDefinitionCommand request)
    {
        // The new version of a never-published form is still its active one, as an edit in place would be, so the next
        // read returns the edit.
        var staysNeverPublished = StaysNeverPublished(live, request);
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
