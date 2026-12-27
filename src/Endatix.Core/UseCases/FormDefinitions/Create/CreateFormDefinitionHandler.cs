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
