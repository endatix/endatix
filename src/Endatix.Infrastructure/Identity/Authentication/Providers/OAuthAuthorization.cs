using System.Globalization;
using System.Security.Claims;
using Endatix.Infrastructure.Data.Config.AppIdentity;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal sealed record ApprovedHomeLogin(long UserId, long TenantId);

internal interface IOAuthConsent
{
    ValueTask<ApprovedHomeLogin?> ConsumeAsync(OpenIddictRequest validatedRequest, CancellationToken cancellationToken);
}

internal sealed class OAuthAuthorization(IOAuthConsent? consent = null) : IOpenIddictServerHandler<HandleAuthorizationRequestContext>
{
    public async ValueTask HandleAsync(HandleAuthorizationRequestContext context)
    {
        var approval = consent is null ? null : await consent.ConsumeAsync(context.Request, context.CancellationToken);
        if (approval is not { UserId: > 0, TenantId: > 0 })
        {
            context.Reject(Errors.AccessDenied, "Interactive approval is unavailable.");
            return;
        }
        var identity = new ClaimsIdentity("OAuth");
        identity.SetClaim(Claims.Subject, approval.UserId.ToString(CultureInfo.InvariantCulture));
        identity.SetClaim(ClaimNames.TenantId, approval.TenantId.ToString(CultureInfo.InvariantCulture));
        identity.SetPresenters(OAuthCliRegistration.CLIENT);
        identity.SetResources(context.Request.GetResources());
        identity.SetScopes(context.Request.GetScopes());
        context.SignIn(new ClaimsPrincipal(identity));
    }
}
