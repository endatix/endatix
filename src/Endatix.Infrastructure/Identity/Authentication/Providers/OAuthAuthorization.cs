using System.Globalization;
using System.Security.Claims;
using Endatix.Infrastructure.Data.Config.AppIdentity;
using Endatix.Infrastructure.Identity.Authentication.Interactions;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal sealed record ApprovedHomeLogin(long UserId, long TenantId);

internal sealed class OAuthAuthorization : IOpenIddictServerHandler<HandleAuthorizationRequestContext>
{
    internal static OpenIddictServerHandlerDescriptor Unpaired { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<HandleAuthorizationRequestContext>().UseSingletonHandler<OAuthAuthorization>().Build();

    public ValueTask HandleAsync(HandleAuthorizationRequestContext context)
    {
        context.Reject(Errors.AccessDenied, "Interactive approval is unavailable.");
        return default;
    }

    internal static ClaimsPrincipal Principal(ApprovedHomeLogin approval, string resource, bool renew)
    {
        var identity = new ClaimsIdentity("OAuth");
        identity.SetClaim(Claims.Subject, approval.UserId.ToString(CultureInfo.InvariantCulture));
        identity.SetClaim(ClaimNames.TenantId, approval.TenantId.ToString(CultureInfo.InvariantCulture));
        identity.SetPresenters(OAuthCliRegistration.CLIENT);
        identity.SetResources(resource);
        identity.SetScopes(renew ? [Scopes.OfflineAccess] : Array.Empty<string>());
        return new ClaimsPrincipal(identity);
    }

    internal static ClaimsPrincipal Principal(OAuthInteraction row) =>
        Principal(new(row.UserId, row.TenantId), row.Resource, row.RenewalApproved)
            .SetClaim(InitialGrantValidation.INTERACTION_CLAIM, row.Id);
}
