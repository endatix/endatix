using Endatix.Api.Common;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.Forms.Update;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.Forms;

/// <summary>
/// Endpoint for updating a form.
/// </summary>
public class Update(IMediator mediator) : Endpoint<UpdateFormRequest, Results<Ok<UpdateFormResponse>, ProblemHttpResult>>
{
    /// <summary>
    /// Configures the endpoint settings.
    /// </summary>
    public override void Configure()
    {
        Put("forms/{formId}");
        Permissions(Actions.Forms.Edit);
        Summary(s =>
        {
            s.Summary = "Update a form";
            s.Description = "Updates a form. Changing isEnabled closes or opens the form; on a published form it needs the forms.publish permission.";
            s.ExampleRequest = new UpdateFormRequest
            {
                FormId = 1,
                Name = "Customer satisfaction",
                Description = "Updated description.",
                IsEnabled = true,
            };
            s.ResponseExamples[200] = new UpdateFormResponse
            {
                Id = "1",
                Name = "Customer satisfaction",
                Description = "Updated description.",
                IsEnabled = true,
                IsPublic = false,
            };
            s.Responses[200] = "Form updated successfully.";
            s.Responses[400] = "Invalid input data.";
            s.Responses[403] = "The forms.edit permission is required, and forms.publish as well to close or open a published form.";
            s.Responses[404] = "Form not found.";
            s.Responses[409] = "The form's current settings or responses do not allow the change, or the form changed while it was being saved. Turning on one response per person after people have sent several returns their number in `peopleWithSeveral`.";
        });
        Description(builder => builder
            .Produces<UpdateFormResponse>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<UpdateFormResponse>, ProblemHttpResult>> ExecuteAsync(UpdateFormRequest request, CancellationToken ct)
    {
        var folderId = request.FolderId.ParseToLong();

        var result = await mediator.Send(
            new UpdateFormCommand(
                request.FormId,
                request.Name!,
                request.Description,
                request.IsEnabled!.Value,
                request.WebHookSettingsJson,
                new UpdateFormOptions(request.LimitOnePerUser, request.SubmissionTokenExpiryHours, request.ClearSubmissionTokenExpiryHours, request.Metadata, folderId)),
            ct);

        return TypedResultsBuilder
            .MapResult(result, FormMapper.Map<UpdateFormResponse>)
            .SetTypedResults<Ok<UpdateFormResponse>, ProblemHttpResult>();
    }
}
