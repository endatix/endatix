using Endatix.Api.Common;
using Endatix.Api.Infrastructure;
using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Authorization.Access;
using Endatix.Core.Infrastructure;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Features.AccessControl;
using FastEndpoints;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Endatix.Core.Infrastructure.Logging;

namespace Endatix.Api.Endpoints.Public.Forms;

/// <summary>
/// Public BFF endpoint for ReBAC on share/embed pages (form + optional submission token).
/// Uses FormId + Token + TokenType (submission is resolved from token when applicable).
/// </summary>
public sealed class GetFormPublicAccess(
    IResourceAccessQuery<PublicFormAccessData, PublicFormAccessContext> publicFormAccessPolicy,
    IClosedFormAccess closedFormAccess
) : Endpoint<GetFormPublicAccessRequest, Results<Ok<GetFormPublicAccessResponse>, ProblemHttpResult>>
{
    /// <summary>
    /// Why a form is unavailable, as a stable <c>reason</c> beside the <c>form_unavailable</c> error code. Values are only
    /// ever added: a later quota or schedule gets its own.
    /// </summary>
    internal const string FORM_CLOSED_REASON = "form_closed";

    private const string FORM_CLOSED_TITLE = "This survey is closed";
    private const string FORM_CLOSED_DETAIL = "It is not taking responses at the moment.";

    public override void Configure()
    {
        Get("forms/{formId}/access");
        Group<PublicApiGroup>();
        AllowAnonymous();
        Summary(s =>
        {
            s.Summary = "Get public form access";
            s.Description = "Gets permissions for a form and its submissions in public/token context (no auth).";
            s.Responses[200] = "Permissions retrieved successfully.";
            s.Responses[400] = "Invalid input data.";
            s.Responses[403] = "The caller may not open the form, or the form is closed. A closed form answers with the errorCode form_unavailable and the reason form_closed.";
            s.Responses[404] = "Form not found.";
        });
        Description(builder => builder
            .Produces<GetFormPublicAccessResponse>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound));
    }

    public override async Task<Results<Ok<GetFormPublicAccessResponse>, ProblemHttpResult>> ExecuteAsync(
        GetFormPublicAccessRequest request,
        CancellationToken ct)
    {
        var context = new PublicFormAccessContext(request.FormId, request.Token, request.TokenType);
        var accessDataResult = await publicFormAccessPolicy.GetAccessData(context, ct);
        if (accessDataResult.IsNotFound() && await closedFormAccess.IsClosedForCallerAsync(context, ct))
        {
            return FormClosed();
        }

        return TypedResultsBuilder
            .MapResult(accessDataResult, GetFormPublicAccessResponse.FromCached)
            .SetTypedResults<Ok<GetFormPublicAccessResponse>, ProblemHttpResult>();
    }

    private static ProblemHttpResult FormClosed()
    {
        var problem = EndatixProblemDetails.Create(
            StatusCodes.Status403Forbidden, FORM_CLOSED_TITLE, FORM_CLOSED_DETAIL, errorCode: EndatixProblemCodes.FORM_UNAVAILABLE);
        problem.Extensions["reason"] = FORM_CLOSED_REASON;
        return TypedResults.Problem(problem);
    }
}

/// <summary>
/// Request model for getting public form access (anonymous/token).
/// </summary>
public sealed class GetFormPublicAccessRequest
{
    /// <summary>
    /// The form ID (from route).
    /// </summary>
    public long FormId { get; set; }

    /// <summary>
    /// The token (access token or submission token). When set, TokenType must be set.
    /// </summary>
    [Sensitive(SensitivityType.Secret)]
    public string? Token { get; set; }

    /// <summary>
    /// The type of token when Token is provided.
    /// </summary>
    public SubmissionTokenType? TokenType { get; set; }
}

/// <summary>
/// Validator for the <see cref="GetFormPublicAccessRequest"/> model.
/// </summary>
public sealed class GetFormPublicAccessValidator : Validator<GetFormPublicAccessRequest>
{
    public GetFormPublicAccessValidator()
    {
        RuleFor(x => x.FormId)
            .GreaterThan(0);

        RuleFor(x => x.Token)
            .NotEmpty()
            .When(x => x.Token != null);

        RuleFor(x => x.TokenType)
            .NotNull()
            .IsInEnum()
            .When(x => !string.IsNullOrEmpty(x.Token));

        RuleFor(x => x.TokenType)
            .Null()
            .When(x => string.IsNullOrEmpty(x.Token))
            .WithMessage("Token must be provided when Token Type is specified.");
    }
}

/// <summary>
/// Response model for getting public form access (anonymous/token).
/// </summary>
/// <param name="FormId">The form ID.</param>
/// <param name="SubmissionId">The submission ID.</param>
/// <param name="FormPermissions">The form permissions.</param>
/// <param name="SubmissionPermissions">The submission permissions.</param>
/// <param name="LimitOnePerUser">Whether the form enforces one response per user.</param>
/// <param name="HasUserSubmitted">Whether the current user already has a submission for this form.</param>
/// <param name="CanStartNewSubmission">Whether the current access context can start a new submission.</param>
/// <param name="IsRespondentTestMode">Whether the current respondent is creating a test submission.</param>
/// <param name="CachedAt">The cached at.</param>
/// <param name="ExpiresAt">The expires at.</param>
/// <param name="ETag">The ETag.</param>
public sealed record GetFormPublicAccessResponse(
    string FormId,
    string? SubmissionId,
    IReadOnlySet<string> FormPermissions,
    IReadOnlySet<string> SubmissionPermissions,
    bool LimitOnePerUser,
    bool HasUserSubmitted,
    bool CanStartNewSubmission,
    bool IsRespondentTestMode,
    DateTime CachedAt,
    DateTime ExpiresAt,
    string ETag
) : ICachedData
{
    /// <summary>
    /// Creates a new instance of the <see cref="GetFormPublicAccessResponse"/> from a cached <see cref="PublicFormAccessData"/>.
    /// </summary>
    /// <param name="cached">The cached <see cref="PublicFormAccessData"/>.</param>
    /// <returns>The <see cref="GetFormPublicAccessResponse"/>.</returns>
    public static GetFormPublicAccessResponse FromCached(ICachedData<PublicFormAccessData> cached)
        => new(
            cached.Data.FormId,
            cached.Data.SubmissionId,
            cached.Data.FormPermissions,
            cached.Data.SubmissionPermissions,
            cached.Data.LimitOnePerUser,
            cached.Data.HasUserSubmitted,
            cached.Data.CanStartNewSubmission,
            cached.Data.IsRespondentTestMode,
            cached.CachedAt,
            cached.ExpiresAt,
            cached.ETag);
}
