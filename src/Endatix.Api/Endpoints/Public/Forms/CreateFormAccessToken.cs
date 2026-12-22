using Endatix.Api.Common;
using Endatix.Api.Infrastructure;
using Endatix.Core.Authorization.Access;
using Endatix.Core.UseCases.Authorization.PublicForm;
using FastEndpoints;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Endatix.Api.Endpoints.Public.Forms;

/// <summary>
/// Issue a short-lived JWT for public data list search/display-value endpoints.
/// </summary>
public sealed class CreateFormAccessToken(IMediator mediator)
    : Endpoint<CreateFormAccessTokenRequest, Results<Ok<CreateFormAccessTokenResponse>, ProblemHttpResult>>
{
    /// <summary>Tokens one client may request per minute, as many as submission opens.</summary>
    public const int REQUESTS_PER_MINUTE = 60;

    /// <inheritdoc />
    public override void Configure()
    {
        Post("forms/{formId}/access-tokens");
        Group<PublicApiGroup>();
        AllowAnonymous();
        Throttle(REQUESTS_PER_MINUTE, 60);
        Summary(s =>
        {
            s.Summary = "Create form access token";
            s.Description =
                "Returns a JWT for Forms based access control (ReBAC). Requires the form id to be provided in the route. " +
                "A token issued for a public form stops working once the form is private, disabled or deleted. " +
                $"Limited to {REQUESTS_PER_MINUTE} requests a minute per client.";
            s.Responses[200] = "Form access token created successfully.";
            s.Responses[400] = "Invalid request or access data.";
            s.Responses[404] = "Form not found.";
            s.Responses[429] = "Too many requests.";
        });
        Description(builder => builder
            .Produces<CreateFormAccessTokenResponse>(StatusCodes.Status200OK, "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests));
    }

    /// <inheritdoc />
    public override async Task<Results<Ok<CreateFormAccessTokenResponse>, ProblemHttpResult>> ExecuteAsync(
        CreateFormAccessTokenRequest request,
        CancellationToken ct)
    {
        CreateFormAccessTokenCommand command = new(request.FormId, request.Token, request.TokenType);

        var result = await mediator.Send(command, ct).ConfigureAwait(false);

        return TypedResultsBuilder
            .MapResult(result, static dto => new CreateFormAccessTokenResponse(dto.Token, dto.ExpiresAtUtc))
            .SetTypedResults<Ok<CreateFormAccessTokenResponse>, ProblemHttpResult>();
    }
}

/// <summary>
/// Optional body when minting a form access token (form id comes from the route).
/// </summary>
public sealed class CreateFormAccessTokenRequest
{
    /// <summary>
    /// Route: form id.
    /// </summary>
    public long FormId { get; set; }

    /// <summary>
    /// Optional token of the caller's response (same as public form access endpoint). It opens a private form through a
    /// share link, and lets the respondent search the lists of the form version they started on.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>
    /// Optional token type when <see cref="Token"/> is set.
    /// </summary>
    public SubmissionTokenType? TokenType { get; set; }
}

/// <summary>
/// Issued token response.
/// </summary>
public sealed record CreateFormAccessTokenResponse(string Token, DateTime ExpiresAtUtc);

/// <summary>
/// Validates <see cref="CreateFormAccessTokenRequest"/>.
/// </summary>
public sealed class CreateFormAccessTokenValidator : Validator<CreateFormAccessTokenRequest>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CreateFormAccessTokenValidator"/> class.
    /// </summary>
    public CreateFormAccessTokenValidator()
    {
        RuleFor(x => x.FormId).GreaterThan(0);

        RuleFor(x => x.Token)
            .NotEmpty()
            .When(x => x.TokenType is not null);

        RuleFor(x => x.TokenType)
            .NotNull()
            .IsInEnum()
            .When(x => !string.IsNullOrEmpty(x.Token));

        RuleFor(x => x.TokenType)
            .Null()
            .When(x => string.IsNullOrEmpty(x.Token))
            .WithMessage("Token must be provided when Token Type is specified.");

        RuleFor(x => x.TokenType)
            .Must(t => t is not SubmissionTokenType.FormToken)
            .WithMessage("FormToken cannot be used to issue form access tokens.");
    }
}
