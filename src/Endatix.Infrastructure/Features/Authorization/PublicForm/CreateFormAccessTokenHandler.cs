using System.Globalization;
using Ardalis.GuardClauses;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Authorization.Access;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Authorization.PublicForm;
using Endatix.Infrastructure.Features.AccessControl;

namespace Endatix.Infrastructure.Features.Authorization.PublicForm;

/// <summary>
/// Handles <see cref="CreateFormAccessTokenCommand"/>.
/// </summary>
public sealed class CreateFormAccessTokenHandler(
    IFormRuntimeScopeReader runtimeScopeReader,
    IResourceAccessQuery<PublicFormAccessData, PublicFormAccessContext> publicFormAccessPolicy,
    IFormAccessTokenService formFrameTokenService,
    ICurrentUserAuthorizationService authorizationService,
    ISubmissionAccessTokenService submissionAccessTokens
) : ICommandHandler<CreateFormAccessTokenCommand, Result<FormAccessTokenDto>>
{
    private const string UNAUTHORIZED_MESSAGE = "You must be authenticated to access this form";
    private const string FORBIDDEN_MESSAGE = "You are not allowed to access this form";
    private const string FORM_NOT_FOUND_MESSAGE = "Form not found";

    /// <inheritdoc />
    public async Task<Result<FormAccessTokenDto>> Handle(CreateFormAccessTokenCommand request, CancellationToken cancellationToken)
    {
        Guard.Against.Null(request);

        if (request.AccessTokenType is SubmissionTokenType.FormToken)
        {
            return Result.Forbidden("Cannot use FormToken to mint new token");
        }

        PublicFormAccessContext accessContext = new(request.FormId, request.AccessToken, request.AccessTokenType);
        var accessResult = await publicFormAccessPolicy
            .GetAccessData(accessContext, cancellationToken);

        if (!accessResult.IsSuccess)
        {
            return accessResult.ToErrorResult<FormAccessTokenDto>();
        }

        var scope = await runtimeScopeReader.GetAsync(request.FormId, cancellationToken).ConfigureAwait(false);
        if (scope is null || !scope.IsEnabled)
        {
            return Result.NotFound(FORM_NOT_FOUND_MESSAGE);
        }

        if (!scope.IsPublic)
        {
            var privateAccess = await CheckPrivateFormAccessAsync(request, scope.TenantId, cancellationToken);
            if (!privateAccess.IsSuccess)
            {
                return privateAccess.ToErrorResult<FormAccessTokenDto>();
            }
        }

        var response = await ReadResponseAsync(request, accessResult.Value.Data, cancellationToken);
        return formFrameTokenService.CreateToken(request.FormId, scope.TenantId, scope.IsPublic, response);
    }

    /// <summary>
    /// The response the policy resolved from the caller's token on this form. A share link's own end goes with it,
    /// because the form access token can outlive the link.
    /// </summary>
    private async Task<FormAccessTokenResponse?> ReadResponseAsync(
        CreateFormAccessTokenCommand request,
        PublicFormAccessData access,
        CancellationToken cancellationToken)
    {
        if (!long.TryParse(access.SubmissionId, CultureInfo.InvariantCulture, out var submissionId))
        {
            return null;
        }

        if (request.AccessTokenType is not SubmissionTokenType.AccessToken)
        {
            return new FormAccessTokenResponse(submissionId, LinkEndsAtUtc: null);
        }

        var link = await submissionAccessTokens.ValidateAccessTokenAsync(request.AccessToken!, cancellationToken);
        return link.IsSuccess ? new FormAccessTokenResponse(submissionId, link.Value.ExpiresAt) : null;
    }

    /// <summary>
    /// Whether the caller may open the form while it is private: a share-link access token the policy accepted for
    /// this form, or a user of the form's tenant with private-form access. Read from the caller's credentials, not
    /// from the form cache, so a caller let in while a cache still says public gets no token. A refusal answers as
    /// <see cref="PublicFormAccessPolicy"/> does: sign in, a missing form for another tenant, or not allowed.
    /// </summary>
    private async Task<Result<bool>> CheckPrivateFormAccessAsync(
        CreateFormAccessTokenCommand request,
        long formTenantId,
        CancellationToken cancellationToken)
    {
        if (request.AccessTokenType is SubmissionTokenType.AccessToken && !string.IsNullOrWhiteSpace(request.AccessToken))
        {
            return Result.Success(true);
        }

        var authData = await authorizationService.GetAuthorizationDataAsync(cancellationToken);
        if (!authData.IsSuccess)
        {
            return authData.ToErrorResult<bool>();
        }

        var caller = authData.Value;
        if (caller is null || caller.UserId == AuthorizationData.ANONYMOUS_USER_ID)
        {
            return Result.Unauthorized(UNAUTHORIZED_MESSAGE);
        }

        if (caller.TenantId != formTenantId)
        {
            return Result.NotFound(FORM_NOT_FOUND_MESSAGE);
        }

        return caller.HasPermission(Actions.Access.PrivateForms)
            ? Result.Success(true)
            : Result.Forbidden(FORBIDDEN_MESSAGE);
    }
}
