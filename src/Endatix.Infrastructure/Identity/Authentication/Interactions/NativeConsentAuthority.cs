using Endatix.Core.Abstractions;
using Microsoft.AspNetCore.Http;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed record NativeConsentLogin(AccessTokenSession Session, string Bearer, string? Assertion);

internal sealed class NativeConsentAuthority(AuthenticatedLogin login, IUserTokenService tokens, IHttpContextAccessor http)
{
    internal async Task<NativeConsentLogin?> CurrentAsync(InteractionStore store, CancellationToken ct)
    {
        var signed = await login.ReadReviewLoginAsync(tokens);
        if (!signed.IsSuccess || signed.Value.Issuer is null || BearerAccessTokenResolver.Resolve(http) is not { } bearer
            || !await store.IsActiveAsync(signed.Value, ct))
        {
            return null;
        }

        var header = http.HttpContext!.Request.Headers["Endatix-OAuth-Consent"];
        return new(signed.Value, bearer, header.Count == 1 ? header[0] : null);
    }
}
