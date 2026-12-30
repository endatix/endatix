using Ardalis.GuardClauses;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using MediatR;

namespace Endatix.Core.UseCases.FormDefinitions.Create;

/// <summary>
/// Adds a version to a form, live unless it is a draft, then publishes <see cref="FormDefinitionChangedEvent"/>.
/// </summary>
/// <param name="formsRepository">The forms, with their versions.</param>
/// <param name="tenantContext">The tenant the version belongs to.</param>
/// <param name="authorizationService">Checks the publish permission of a write that publishes.</param>
/// <param name="mediator">Publishes the in-process change notification.</param>
public class CreateFormDefinitionHandler(
    IFormsRepository formsRepository,
    ITenantContext tenantContext,
    ICurrentUserAuthorizationService authorizationService,
    IMediator mediator) : ICommandHandler<CreateFormDefinitionCommand, Result<FormDefinition>>
{
    public async Task<Result<FormDefinition>> Handle(CreateFormDefinitionCommand request, CancellationToken cancellationToken)
    {
        Guard.Against.NegativeOrZero(tenantContext.TenantId);

        var form = await ReadFormAsync(request, cancellationToken);
        if (form == null)
        {
            return Result.NotFound("Form not found.");
        }

        var access = await authorizationService.ValidatePublishAsync(!request.IsDraft, cancellationToken);
        if (!access.IsSuccess)
        {
            return access;
        }

        var newFormDefinition = new FormDefinition(tenantContext.TenantId, request.IsDraft, request.JsonData);
        form.AddFormDefinition(newFormDefinition);
        if (!newFormDefinition.IsDraft)
        {
            form.SetActiveFormDefinition(newFormDefinition);
        }

        return await formsRepository.TryUpdateAsync(form, cancellationToken).ThenAsync(() => mediator.Publish(new FormDefinitionChangedEvent(form.Id), cancellationToken), Result<FormDefinition>.Created(newFormDefinition));
    }

    // A published version that replaces a never-published one takes its mark, so only then is the live version read:
    // saving the form writes the rows it loaded back. The form is read first, so a first version added in between
    // fails the save on the form's version instead of keeping its mark.
    private async Task<Form?> ReadFormAsync(CreateFormDefinitionCommand request, CancellationToken cancellationToken)
    {
        var form = await formsRepository.GetByIdAsync(request.FormId, cancellationToken);
        if (form is null || request.IsDraft ||
            !await formsRepository.AnyAsync(new NeverPublishedFormByIdSpec(request.FormId), cancellationToken))
        {
            return form;
        }

        return await formsRepository.SingleOrDefaultAsync(new ActiveFormDefinitionByFormIdSpec(request.FormId), cancellationToken);
    }
}
