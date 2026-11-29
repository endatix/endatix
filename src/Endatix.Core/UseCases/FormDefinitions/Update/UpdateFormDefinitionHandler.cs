using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDefinitions.GetById;
using MediatR;

namespace Endatix.Core.UseCases.FormDefinitions.Update;

/// <summary>Handles the legacy definition command during the publishing transition.</summary>
public class UpdateFormDefinitionHandler : ICommandHandler<UpdateFormDefinitionCommand, Result<FormDefinition>>
{
    private readonly IMediator _mediator;

    /// <summary>Retains the constructor used by existing package consumers.</summary>
    public UpdateFormDefinitionHandler(IRepository<FormDefinition> repository, IMediator mediator)
    {
        _ = repository;
        _mediator = mediator;
    }

    /// <inheritdoc/>
    public async Task<Result<FormDefinition>> Handle(UpdateFormDefinitionCommand request, CancellationToken cancellationToken)
    {
        var found = await _mediator.Send(new GetFormDefinitionByIdQuery(request.FormId, request.DefinitionId), cancellationToken);
        return found.IsSuccess ? Result<FormDefinition>.Conflict(
            new ExistingResource("definition_published", "definitionId", request.DefinitionId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            "Definitions cannot be overwritten. Save the form draft instead.") : found;
    }
}
