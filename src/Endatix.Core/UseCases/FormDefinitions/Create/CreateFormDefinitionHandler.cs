using Ardalis.GuardClauses;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using MediatR;

namespace Endatix.Core.UseCases.FormDefinitions.Create;

public class CreateFormDefinitionHandler(
    IFormsRepository formsRepository,
    ITenantContext tenantContext,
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

        var newFormDefinition = await NewVersionAsync(request, cancellationToken);
        form.AddFormDefinition(newFormDefinition);
        if (!newFormDefinition.IsDraft)
        {
            form.SetActiveFormDefinition(newFormDefinition);
        }

        return await formsRepository.TryUpdateAsync(form, cancellationToken).ThenAsync(() => mediator.Publish(new FormDefinitionChangedEvent(form.Id), cancellationToken), Result<FormDefinition>.Created(newFormDefinition));
    }

    /// <summary>A draft added here replaces the live version, so it keeps the mark of a form that was never published.</summary>
    private async Task<FormDefinition> NewVersionAsync(CreateFormDefinitionCommand request, CancellationToken cancellationToken)
    {
        var live = request.IsDraft
            ? await formsRepository.FirstOrDefaultAsync(new LiveVersionMarkSpec(request.FormId), cancellationToken)
            : null;
        return live is { AwaitsFirstPublish: true }
            ? FormDefinition.Unpublished(tenantContext.TenantId, request.JsonData)
            : new FormDefinition(tenantContext.TenantId, request.IsDraft, request.JsonData);
    }
}
