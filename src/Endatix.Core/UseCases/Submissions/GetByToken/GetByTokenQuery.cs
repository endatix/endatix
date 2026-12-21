using Ardalis.GuardClauses;
using Endatix.Core.Infrastructure.Logging;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Submissions.GetByToken;

/// <summary>
/// Query for getting a submission by FormId and Token. <see cref="RequiredPermission"/> is the permission a caller
/// needs to read the bound definition of a form that is not public, as for the active definition.
/// </summary>
public record GetByTokenQuery : IQuery<Result<ResumedSubmission>>
{
    /// <summary>The form the submission belongs to.</summary>
    public long FormId { get; init; }

    /// <summary>The respondent's submission token.</summary>
    public string Token { get; init; }

    /// <summary>The permission that reads the bound definition of a form that is not public.</summary>
    [LogValue]
    public string RequiredPermission { get; init; }

    /// <summary>Creates the query; every argument is required.</summary>
    public GetByTokenQuery(long formId, string token, string requiredPermission)
    {
        Guard.Against.NegativeOrZero(formId);
        Guard.Against.NullOrEmpty(token);
        Guard.Against.NullOrEmpty(requiredPermission);

        FormId = formId;
        Token = token;
        RequiredPermission = requiredPermission;
    }
}
