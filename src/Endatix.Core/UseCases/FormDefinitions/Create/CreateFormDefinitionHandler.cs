using Ardalis.GuardClauses;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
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

        var form = await formsRepository.GetByIdAsync(request.FormId, cancellationToken);
        if (form == null)
        {
            return Result.NotFound("Form not found.");
        }

        // A draft goes live too when the form has no live version yet.
        var publishes = !request.IsDraft || form is { ActiveDefinition: null, ActiveDefinitionId: null };
        var access = await authorizationService.ValidatePublishAsync(publishes, cancellationToken);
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
}
