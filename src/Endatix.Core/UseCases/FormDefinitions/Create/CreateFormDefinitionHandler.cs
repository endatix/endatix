using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using MediatR;

namespace Endatix.Core.UseCases.FormDefinitions.Create;

/// <summary>Handles the legacy definition command during the publishing transition.</summary>
public class CreateFormDefinitionHandler : ICommandHandler<CreateFormDefinitionCommand, Result<FormDefinition>>
{
    private readonly IMediator _mediator;

    /// <summary>Retains the constructor used by existing package consumers.</summary>
    public CreateFormDefinitionHandler(IFormsRepository formsRepository, ITenantContext tenantContext, IMediator mediator)
    {
        _ = formsRepository;
        _ = tenantContext;
        _mediator = mediator;
    }

    /// <inheritdoc/>
    public async Task<Result<FormDefinition>> Handle(CreateFormDefinitionCommand request, CancellationToken cancellationToken)
    {
        var command = new PublishLegacyDefinition(request.FormId, request.JsonData, RequireActive: false);
        var result = await _mediator.Send(command, cancellationToken);
        return result.IsSuccess ? Result<FormDefinition>.Created(result.Value) : result;
    }
}
