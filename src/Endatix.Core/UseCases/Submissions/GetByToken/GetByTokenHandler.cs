using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Specifications;

namespace Endatix.Core.UseCases.Submissions.GetByToken;

/// <summary>
/// Handler for getting a submission by token. The token resumes the respondent's own submission: the read checks the
/// token, the form and that the form is enabled, as PartialUpdateByToken does. The definition the submission is bound to
/// follows the active definition's rule (GetActiveFormDefinitionHandler): a form that is not public needs the caller to
/// pass <see cref="GetByTokenQuery.RequiredPermission"/>, otherwise the submission comes back without it.
/// </summary>
public class GetByTokenHandler(
    IRepository<Submission> repository,
    ISubmissionTokenService tokenService,
    ICurrentUserAuthorizationService authorizationService) : IQueryHandler<GetByTokenQuery, Result<ResumedSubmission>>
{
    /// <inheritdoc/>
    public async Task<Result<ResumedSubmission>> Handle(GetByTokenQuery request, CancellationToken cancellationToken)
    {
        var tokenResult = await tokenService.ResolveTokenAsync(request.Token, cancellationToken);
        if (!tokenResult.IsSuccess)
        {
            return Result.Invalid(SubmissonTokenErrors.ValidationErrors.SubmissionTokenInvalid);
        }

        var submissionId = tokenResult.Value;

        var submissionSpec = new SubmissionWithDefinitionAndFormSpec(request.FormId, submissionId);
        var submission = await repository.SingleOrDefaultAsync(submissionSpec, cancellationToken);

        if (submission == null)
        {
            return Result.NotFound("Submission not found");
        }

        if (!submission.Form.IsEnabled)
        {
            return Result.NotFound("Form not found");
        }

        return Result.Success(await ResumeAsync(submission, request.RequiredPermission, cancellationToken));
    }

    // The bound definition follows the active definition's rule (GetActiveFormDefinitionHandler): a public form for
    // anyone, a private one only for a caller who passes the private-form check.
    private async Task<ResumedSubmission> ResumeAsync(
        Submission submission, string requiredPermission, CancellationToken cancellationToken)
    {
        var canReadDefinition = submission.Form.IsPublic
            || (await authorizationService.ValidateAccessAsync(requiredPermission, cancellationToken)).IsSuccess;
        return new ResumedSubmission(submission, canReadDefinition);
    }
}
