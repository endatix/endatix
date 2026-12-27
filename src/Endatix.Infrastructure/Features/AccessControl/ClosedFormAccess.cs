using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Authorization.Access;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Specifications;

namespace Endatix.Infrastructure.Features.AccessControl;

/// <inheritdoc />
/// <remarks>
/// Reads nothing from a shared cache, so opening the form ends the answer at once. A host's own scope reader still
/// decides whether the form exists and is open.
/// </remarks>
internal sealed class ClosedFormAccess(
    IFormRuntimeScopeReader scopeReader,
    IRepository<Form> forms,
    PrivateFormTokens tokens,
    ICurrentUserAuthorizationService authorizationService) : IClosedFormAccess
{
    /// <inheritdoc />
    public async Task<bool> IsClosedForCallerAsync(PublicFormAccessContext context, CancellationToken cancellationToken)
    {
        var scope = await scopeReader.GetAsync(context.FormId, cancellationToken);
        return scope is { IsEnabled: false }
            && await forms.AnyAsync(new ClosedFormSpec(context.FormId), cancellationToken)
            && (scope.IsPublic || await MayOpenPrivateFormAsync(context, scope.TenantId, cancellationToken));
    }

    private Task<bool> MayOpenPrivateFormAsync(PublicFormAccessContext context, long formTenantId, CancellationToken cancellationToken) =>
        context.TokenType is SubmissionTokenType.AccessToken or SubmissionTokenType.FormToken
            ? tokens.OpenAsync(context, formTenantId, cancellationToken)
            : IsAllowedUserAsync(formTenantId, cancellationToken);

    private async Task<bool> IsAllowedUserAsync(long formTenantId, CancellationToken cancellationToken)
    {
        var caller = await authorizationService.GetAuthorizationDataAsync(cancellationToken);
        return caller is { IsSuccess: true, Value: { } user }
            && user.UserId != AuthorizationData.ANONYMOUS_USER_ID
            && user.TenantId == formTenantId
            && user.HasPermission(Actions.Access.PrivateForms);
    }
}
