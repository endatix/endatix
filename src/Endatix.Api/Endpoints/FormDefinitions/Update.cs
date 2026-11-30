using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.FormDefinitions.Update;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormDefinitions;

/// <summary>
/// Endpoint for updating a form definition.
/// </summary>
public class Update(IMediator mediator) : Endpoint<UpdateFormDefinitionRequest, Results<Ok<UpdateFormDefinitionResponse>, ProblemHttpResult>>
{
    /// <summary>
    /// Configures the endpoint settings.
    /// </summary>
    public override void Configure()
    {
        Put("forms/{formId}/definitions/{definitionId}");
        Permissions(Actions.Forms.Edit);
        Summary(s =>
        {
            s.Summary = "Update a form definition";
            s.Description = "Published definitions are immutable. Save the draft and publish instead.";
            s.ExampleRequest = new UpdateFormDefinitionRequest
            {
                FormId = 1,
                DefinitionId = 1,
                IsDraft = false,
                JsonData = "{}",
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
    public override async Task<Results<Ok<UpdateFormDefinitionResponse>, ProblemHttpResult>> ExecuteAsync(UpdateFormDefinitionRequest request, CancellationToken ct)
    {
        var result = await mediator.Send(
            new UpdateFormDefinitionCommand(request.FormId, request.DefinitionId, request.IsDraft!.Value, request.JsonData!),
            ct);

        return TypedResultsBuilder
            .MapResult(result, FormDefinitionMapper.Map<UpdateFormDefinitionResponse>)
            .SetTypedResults<Ok<UpdateFormDefinitionResponse>, ProblemHttpResult>();
    }
}
