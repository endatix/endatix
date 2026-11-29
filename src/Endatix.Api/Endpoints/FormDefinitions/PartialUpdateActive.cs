using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.FormDefinitions.PartialUpdateActive;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormDefinitions;

/// <summary>
/// Endpoint for partially updating the active form definition.
/// </summary>
public class PartialUpdateActive(IMediator mediator) : Endpoint<PartialUpdateActiveFormDefinitionRequest, Results<Ok<PartialUpdateActiveFormDefinitionResponse>, ProblemHttpResult>>
{
    /// <summary>
    /// Configures the endpoint settings.
    /// </summary>
    public override void Configure()
    {
        Patch("forms/{formId}/definition");
        PermissionsAll(Actions.Forms.Edit, Actions.Forms.PUBLISH);
        Summary(s =>
        {
            s.Summary = "Partially update the active form definition";
            s.Description = "Deprecated: saves and publishes inline. Partially updates the active form definition for a given form.";
            s.ExampleRequest = new PartialUpdateActiveFormDefinitionRequest
            {
                FormId = 1,
                IsDraft = true,
            };
            s.ResponseExamples[200] = FormDefinitionModel.PublishedExample<PartialUpdateActiveFormDefinitionResponse>();
            s.Responses[200] = "Active form definition updated successfully.";
            s.Responses[400] = "Invalid input data.";
            s.Responses[404] = "Form not found.";
            s.Responses[503] = "Publication is unavailable, busy, or requires reconciliation.";
            s.Responses[409] = "The form changed since it was read. Reload before retrying.";
        });
        Description(builder => builder
            .Produces<PartialUpdateActiveFormDefinitionResponse>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable));
    }

    /// <inheritdoc />
    public override async Task<Results<Ok<PartialUpdateActiveFormDefinitionResponse>, ProblemHttpResult>> ExecuteAsync(PartialUpdateActiveFormDefinitionRequest request, CancellationToken ct)
    {
        if (LegacyDefinitionDeprecation.Apply(HttpContext) is { } unavailable)
        {
            return unavailable;
        }
        var result = await mediator.Send(
            new PartialUpdateActiveFormDefinitionCommand(request.FormId, request.IsDraft, request.JsonData),
            ct);

        return TypedResultsBuilder
            .MapResult(result, FormDefinitionMapper.Map<PartialUpdateActiveFormDefinitionResponse>)
            .SetTypedResults<Ok<PartialUpdateActiveFormDefinitionResponse>, ProblemHttpResult>();
    }
}
