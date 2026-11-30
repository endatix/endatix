using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using MediatR;

namespace Endatix.Core.UseCases.FormDefinitions.UpdateActive;

/// <summary>Handles the legacy definition command during the publishing transition.</summary>
public class UpdateActiveFormDefinitionHandler : ICommandHandler<UpdateActiveFormDefinitionCommand, Result<FormDefinition>>
{
    private readonly IMediator _mediator;

    /// <summary>Retains the constructor used by existing package consumers.</summary>
    public UpdateActiveFormDefinitionHandler(IFormsRepository formRepository, IMediator mediator)
    {
        _ = formRepository;
        _mediator = mediator;
    }

    /// <inheritdoc/>
    public async Task<Result<FormDefinition>> Handle(UpdateActiveFormDefinitionCommand request, CancellationToken cancellationToken)
    {
        var command = new PublishLegacyDefinition(request.FormId, request.JsonData, RequireActive: true);
        return await _mediator.Send(command, cancellationToken);
    }
}
