using Endatix.Api.Common;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.UseCases.Forms.PartialUpdate;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.Forms;

/// <summary>
/// Endpoint for partially updating a form.
/// </summary>
public class PartialUpdate(IMediator mediator) : Endpoint<PartialUpdateFormRequest, Results<Ok<PartialUpdateFormResponse>, ProblemHttpResult>>
{
    /// <summary>
    /// Configures the endpoint settings.
    /// </summary>
    public override void Configure()
    {
        Patch("forms/{formId}");
        Permissions(Actions.Forms.Edit);
        Summary(s =>
        {
            s.Summary = "Partially update a form";
            s.Description = "Partially updates a form. Changing isEnabled closes or opens the form; on a published form it needs the forms.publish permission.";
            s.ExampleRequest = new PartialUpdateFormRequest
            {
                FormId = 1,
                Name = "Customer satisfaction",
                IsEnabled = true,
            };
            s.ResponseExamples[200] = new PartialUpdateFormResponse
            {
                Id = "1",
                Name = "Customer satisfaction",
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
            .Produces<PartialUpdateFormResponse>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<PartialUpdateFormResponse>, ProblemHttpResult>> ExecuteAsync(PartialUpdateFormRequest request, CancellationToken ct)
    {
        var folderId = request.FolderId.ParseToLong();

        var result = await mediator.Send(
            new PartialUpdateFormCommand(request.FormId)
            {
                Name = request.Name,
                Description = request.Description,
                IsEnabled = request.IsEnabled,
                IsPublic = request.IsPublic,
                ThemeId = request.ThemeId,
                WebHookSettingsJson = request.WebHookSettingsJson,
                LimitOnePerUser = request.LimitOnePerUser,
                SubmissionTokenExpiryHours = request.SubmissionTokenExpiryHours,
                ClearSubmissionTokenExpiryHours = request.ClearSubmissionTokenExpiryHours,
                Metadata = request.Metadata,
                ClearFolderId = request.ClearFolderId,
                FolderId = folderId,
            },
            ct);

        return TypedResultsBuilder
            .MapResult(result, FormMapper.Map<PartialUpdateFormResponse>)
            .SetTypedResults<Ok<PartialUpdateFormResponse>, ProblemHttpResult>();
    }
}
