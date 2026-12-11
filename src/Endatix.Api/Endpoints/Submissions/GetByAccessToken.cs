using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Endatix.Api.Infrastructure;
using Endatix.Core.Entities;
using Endatix.Core.Features.ReCaptcha;
using Endatix.Core.UseCases.Submissions.GetByAccessToken;

namespace Endatix.Api.Endpoints.Submissions;

/// <summary>
/// Endpoint for getting a submission using an access token.
/// </summary>
public class GetByAccessToken(IMediator mediator, IReCaptchaPolicyService recaptchaPolicy)
    : Endpoint<GetByAccessTokenRequest, Results<Ok<SubmissionDetailsModel>, ProblemHttpResult>>
{
    /// <summary>
    /// Configures the endpoint settings.
    /// </summary>
    public override void Configure()
    {
        Get("forms/{formId}/submissions/by-access-token/{token}");
        AllowAnonymous();
        Summary(s =>
        {
            s.Summary = "Get submission using access token";
            s.Description = "Retrieves submission data using a short-lived access token";
            s.Responses[200] = "Submission retrieved successfully";
            s.Responses[400] = "Invalid token or permissions";
            s.Responses[404] = "Submission not found";
        });
        Description(builder => builder
            .Produces<SubmissionDetailsModel>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound));
    }

    /// <inheritdoc/>
    public override async Task<Results<Ok<SubmissionDetailsModel>, ProblemHttpResult>> ExecuteAsync(
        GetByAccessTokenRequest request,
        CancellationToken ct)
    {
        var query = new GetByAccessTokenQuery(request.FormId, request.Token!);
        var result = await mediator.Send(query, ct);

        return TypedResultsBuilder
            .MapResult(result, MapToSubmissionDetails)
            .SetTypedResults<Ok<SubmissionDetailsModel>, ProblemHttpResult>();
    }

    /// <summary>
    /// Adds whether the form needs a reCAPTCHA token, so the respondent page loads reCAPTCHA before it completes.
    /// </summary>
    private SubmissionDetailsModel MapToSubmissionDetails(Submission submission)
    {
        var model = SubmissionMapper.MapToSubmissionDetails(submission);
        if (model.FormDefinition is not null && submission.Form is not null)
        {
            model.FormDefinition.RequiresReCaptcha = recaptchaPolicy.RequiresReCaptcha(submission.Form);
        }

        return model;
    }
}
