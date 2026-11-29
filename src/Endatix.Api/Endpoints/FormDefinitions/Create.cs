using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.FormDefinitions.Create;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.FormDefinitions;

/// <summary>
/// Endpoint for creating a new form definition.
/// </summary>
public class Create(IMediator mediator) : Endpoint<CreateFormDefinitionRequest, Results<Created<CreateFormDefinitionResponse>, ProblemHttpResult>>
{
    /// <summary>
    /// Configures the endpoint settings.
    /// </summary>
    public override void Configure()
    {
        Post("forms/{formId}/definitions");
        PermissionsAll(Actions.Forms.Edit, Actions.Forms.PUBLISH);
        Summary(s =>
        {
            s.Summary = "Create a new form definition";
            s.Description = "Deprecated: saves and publishes inline. Creates a new form definition for a given form.";
            s.ExampleRequest = new CreateFormDefinitionRequest
            {
                FormId = 1,
                IsDraft = true,
                JsonData = "{}",
            };
            s.ResponseExamples[201] = FormDefinitionModel.PublishedExample<CreateFormDefinitionResponse>();
            s.Responses[201] = "Form definition created successfully.";
            s.Responses[400] = "Invalid input data.";
            s.Responses[404] = "Form not found.";
            s.Responses[503] = "Publication is unavailable, busy, or requires reconciliation.";
            s.Responses[409] = "The form changed since it was read. Reload before retrying.";
        });
        Description(builder => builder
            .Produces<CreateFormDefinitionResponse>(StatusCodes.Status201Created, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable));
    }

    /// <inheritdoc/>
    public override async Task<Results<Created<CreateFormDefinitionResponse>, ProblemHttpResult>> ExecuteAsync(CreateFormDefinitionRequest request, CancellationToken ct)
    {
        if (LegacyDefinitionDeprecation.Apply(HttpContext) is { } unavailable)
        {
            return unavailable;
        }
        var result = await mediator.Send(
            new CreateFormDefinitionCommand(request.FormId, request.IsDraft!.Value, request.JsonData!),
            ct);

        return TypedResultsBuilder
            .MapResult(result, FormDefinitionMapper.Map<CreateFormDefinitionResponse>)
            .SetTypedResults<Created<CreateFormDefinitionResponse>, ProblemHttpResult>();
    }
}
