using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.FormDefinitions.PartialUpdate;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormDefinitions;

/// <summary>
/// Endpoint for partially updating a form definition.
/// </summary>
public class PartialUpdate(IMediator mediator) : Endpoint<PartialUpdateFormDefinitionRequest, Results<Ok<PartialUpdateFormDefinitionResponse>, ProblemHttpResult>>
{
    /// <summary>
    /// Configures the endpoint settings.
    /// </summary>
    public override void Configure()
    {
        Patch("forms/{formId}/definitions/{definitionId}");
        Permissions(Actions.Forms.Edit);
        Summary(s =>
        {
            s.Summary = "Partially update a form definition";
            s.Description = "Published definitions are immutable. Save the draft and publish instead.";
            s.ExampleRequest = new PartialUpdateFormDefinitionRequest
            {
                FormId = 1,
                DefinitionId = 1,
                IsDraft = true,
            };
            s.Responses[409] = "Published definitions cannot be overwritten (definition_published).";
            s.Responses[400] = "Invalid input data.";
            s.Responses[404] = "Form definition or form not found.";
        });
        Description(builder => builder
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status404NotFound));
    }

    /// <inheritdoc />
    public override async Task<Results<Ok<PartialUpdateFormDefinitionResponse>, ProblemHttpResult>> ExecuteAsync(PartialUpdateFormDefinitionRequest request, CancellationToken ct)
    {
        var result = await mediator.Send(
            new PartialUpdateFormDefinitionCommand(request.FormId, request.DefinitionId, request.IsDraft, request.JsonData),
            ct);

        return TypedResultsBuilder
            .MapResult(result, FormDefinitionMapper.Map<PartialUpdateFormDefinitionResponse>)
            .SetTypedResults<Ok<PartialUpdateFormDefinitionResponse>, ProblemHttpResult>();
    }
}
