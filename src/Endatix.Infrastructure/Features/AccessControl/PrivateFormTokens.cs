using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Authorization.Access;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Specifications;

namespace Endatix.Infrastructure.Features.AccessControl;

/// <summary>Whether the token a visitor holds opens a private form without a sign-in.</summary>
internal sealed class PrivateFormTokens(
    IRepository<Submission> submissions,
    ISubmissionAccessTokenService accessTokens,
    IFormAccessTokenService formTokens)
{
    /// <summary>True for a link to one response of the form, and for a form token issued for this private form.</summary>
    public Task<bool> OpenAsync(PublicFormAccessContext context, long formTenantId, CancellationToken cancellationToken) =>
        context.TokenType switch
        {
            SubmissionTokenType.AccessToken => HoldsResponseLinkAsync(context, cancellationToken),
            SubmissionTokenType.FormToken => Task.FromResult(HoldsFormToken(context, formTenantId)),
            _ => Task.FromResult(false),
        };

    private async Task<bool> HoldsResponseLinkAsync(PublicFormAccessContext context, CancellationToken cancellationToken)
    {
        var token = await accessTokens.ValidateAccessTokenAsync(context.Token!, cancellationToken);
        return token.IsSuccess
            && await submissions.AnyAsync(new SubmissionByFormIdAndSubmissionIdSpec(context.FormId, token.Value.SubmissionId), cancellationToken);
    }

    private bool HoldsFormToken(PublicFormAccessContext context, long formTenantId)
    {
        var token = formTokens.ValidateToken(context.Token!);
        return token.IsSuccess
            && token.Value is { IsPublicGrant: false } claims
            && claims.FormId == context.FormId
            && claims.TenantId == formTenantId;
    }
}
