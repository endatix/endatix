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

    internal static ClaimsPrincipal Principal(OAuthInteraction row)
    {
        var approved = row.ApprovedScopes() ?? throw new InvalidOperationException("The recorded OAuth grant is unavailable.");
        var id = row.RequestedScopeText is null ? row.Id : IssuerScopes.PROVENANCE_PREFIX + row.Id;
        var principal = Principal(new(row.UserId, row.TenantId), row.Resource, approved.Renewal)
            .SetScopes(approved.Names).SetClaim(InitialGrantValidation.INTERACTION_CLAIM, id);
        if (row.RequestedScopeText is not null)
        {
            principal.SetClaim(IssuerScopes.PROTECTED_GRANT, "v1:" + approved.Text);
        }

        return principal;
    }
}
