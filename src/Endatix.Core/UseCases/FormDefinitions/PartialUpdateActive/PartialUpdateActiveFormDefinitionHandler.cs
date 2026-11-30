using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using MediatR;

namespace Endatix.Core.UseCases.FormDefinitions.PartialUpdateActive;

/// <summary>Handles the legacy definition command during the publishing transition.</summary>
public class PartialUpdateActiveFormDefinitionHandler : ICommandHandler<PartialUpdateActiveFormDefinitionCommand, Result<FormDefinition>>
{
    private readonly IMediator _mediator;

    /// <summary>Retains the constructor used by existing package consumers.</summary>
    public PartialUpdateActiveFormDefinitionHandler(IFormsRepository formsRepository, IRepository<Submission> submissionsRepository, IMediator mediator)
    {
        _ = formsRepository;
        _ = submissionsRepository;
        _mediator = mediator;
    }

    /// <inheritdoc/>
    public async Task<Result<FormDefinition>> Handle(PartialUpdateActiveFormDefinitionCommand request, CancellationToken cancellationToken)
    {
        var command = new PublishLegacyDefinition(request.FormId, request.JsonData, RequireActive: true);
        return await _mediator.Send(command, cancellationToken);
    }
}
