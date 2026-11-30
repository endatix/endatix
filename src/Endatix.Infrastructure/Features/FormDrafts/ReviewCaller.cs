using System.Globalization;
using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Identity.Authentication;
using Microsoft.AspNetCore.Http;

namespace Endatix.Infrastructure.Features.FormDrafts;

internal sealed record ReviewCaller(DraftReceiptOwner Owner, ReviewLogin Login, AccessTokenSession Session);

internal sealed class ReviewCallerReader(AuthenticatedLogin login, IUserTokenService tokens, IActorAccessor actor)
{
    internal async Task<Result<ReviewCaller>> ReadAsync(long formId)
    {
        var current = await login.ReadReviewLoginAsync(tokens);
        if (!current.IsSuccess || current.Value.Binding is not { } binding || current.Value.Issuer is not { Length: > 0 } issuer
            || current.Value.TenantId <= 0 || actor.Current.UserId != current.Value.UserId)
        {
            return Result.Forbidden();
        }
        var owner = new DraftReceiptOwner(current.Value.TenantId, formId, current.Value.UserId);
        return new ReviewCaller(owner, new(issuer, binding.SessionId, binding.ContextId, binding.ClientId), current.Value);
    }
}

internal sealed class BrowserReviewConsent(ReviewConsentVerifier verifier, IHttpContextAccessor http, TimeProvider clock)
{
    internal Result<Guid> Verify(DraftReview proposal, ReviewCaller caller, ConfirmDraftReview confirmation)
    {
        if (caller.Login.SessionId == proposal.Request.Login.SessionId || caller.Login.Issuer != proposal.Request.Login.Issuer)
        {
            return Result.Forbidden();
        }
        if (confirmation.Version != proposal.Request.Input.Version || confirmation.Binding != proposal.Binding)
        {
            return Result.Conflict("The displayed binding or reviewed Version differs.");
        }
        var bearer = BearerAccessTokenResolver.Resolve(http);
        if (bearer is null)
        {
            return Result.Forbidden();
        }
        var owner = caller.Owner;
        var expected = new ExpectedReviewConsent(Number(owner.UserId), Number(owner.TenantId), Number(owner.FormId),
            proposal.Id, Number(confirmation.Version), proposal.Binding, caller.Login.Issuer, caller.Login.SessionId, bearer);
        return verifier.Verify(confirmation.Assertion, expected, (clock.GetUtcNow(), proposal.ExpiresAt));
    }

    internal static string Number(long n) => n.ToString(CultureInfo.InvariantCulture);
}
