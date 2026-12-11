using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Entities;
using Endatix.Core.Features.ReCaptcha;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;
using Endatix.Core.UseCases.Submissions.PartialUpdate;
using MediatR;

namespace Endatix.Core.UseCases.Submissions.PartialUpdateByAccessToken;

/// <summary>
/// Handler for partially updating a form submission by access token.
/// </summary>
public class PartialUpdateByAccessTokenHandler(
    ISender sender,
    IRepository<Submission> submissionRepository,
    ISubmissionAccessTokenService accessTokenService,
    ISubmissionTokenService submissionTokens,
    IReCaptchaPolicyService recaptchaService
    ) : ICommandHandler<PartialUpdateByAccessTokenCommand, Result<Submission>>
{
    public async Task<Result<Submission>> Handle(PartialUpdateByAccessTokenCommand request, CancellationToken cancellationToken)
    {
        var tokenValidationResult = await accessTokenService.ValidateAccessTokenAsync(request.AccessToken, cancellationToken);
        if (!tokenValidationResult.IsSuccess)
        {
            return Result.Invalid(tokenValidationResult.ValidationErrors);
        }

        var tokenClaims = tokenValidationResult.Value;
        var hasEditPermission = tokenClaims.Permissions.Contains(SubmissionAccessTokenPermissions.Edit.Name) ||
                                tokenClaims.Permissions.Contains(SubmissionAccessTokenPermissions.Submit.Name);
        if (!hasEditPermission)
        {
            return Result.Forbidden("Token does not have edit permission");
        }

        var submissionSpec = new SubmissionWithDefinitionAndFormSpec(request.FormId, tokenClaims.SubmissionId);
        var submission = await submissionRepository.SingleOrDefaultAsync(submissionSpec, cancellationToken);
        if (submission == null)
        {
            return Result.NotFound("Submission not found");
        }

        if (!submission.Form.IsEnabled)
        {
            return Result.NotFound("Form not found");
        }

        if (await IsClosedToTokenAsync(submission, tokenClaims, cancellationToken))
        {
            return Result.NotFound(submission.IsComplete ? "Submission completed" : "Submission screened out");
        }

        var recaptchaResult = await ValidateReCaptchaAsync(submission, request, cancellationToken);
        if (!recaptchaResult.IsSuccess)
        {
            return recaptchaResult;
        }

        return await sender.Send(new PartialUpdateSubmissionCommand(
            SubmissionId: tokenClaims.SubmissionId,
            FormId: request.FormId,
            IsComplete: request.IsComplete,
            CurrentPage: request.CurrentPage,
            JsonData: request.JsonData,
            Metadata: request.Metadata,
            CollectionOutcome: request.CollectionOutcome), cancellationToken);
    }

    /// <summary>
    /// A fill-in token stops at the end of its response unless the tenant keeps submission tokens valid after it.
    /// </summary>
    private async Task<bool> IsClosedToTokenAsync(Submission submission, SubmissionAccessTokenClaims tokenClaims, CancellationToken cancellationToken) =>
        tokenClaims.EndsWithResponse
        && (submission.IsComplete || submission.IsScreenedOut)
        && !await submissionTokens.AcceptsTokenAsync(submission.Id, cancellationToken);

    /// <summary>
    /// Runs the form's reCAPTCHA check on a terminal transition (a complete or an outcome) of a response that is
    /// still open, as the by-token update does. A save on a response that already ended (an edit-link save, or a
    /// repeat the tenant's token setting lets through) ends nothing new, so it is not checked again.
    /// </summary>
    private async Task<Result> ValidateReCaptchaAsync(Submission submission, PartialUpdateByAccessTokenCommand request, CancellationToken cancellationToken)
    {
        var hasEnded = submission.IsComplete
            || submission.CollectionStatus.Phase is CollectionPhase.Completed or CollectionPhase.Closed;
        var isTerminalTransition = !hasEnded
            && ((request.IsComplete ?? false) || request.CollectionOutcome is not null);
        var validationContext = new SubmissionVerificationContext(
            submission.Form,
            isTerminalTransition,
            request.JsonData,
            request.ReCaptchaToken);

        var recaptchaResult = await recaptchaService.ValidateReCaptchaAsync(validationContext, cancellationToken);

        return recaptchaResult.IsSuccess
            ? Result.Success()
            : Result.Invalid(ReCaptchaErrors.ValidationErrors.ReCaptchaVerificationFailed);
    }
}
