using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Endatix.Core.Abstractions.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenIddict.Validation.AspNetCore;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal sealed class ResourceAdmissionOptions : AuthenticationSchemeOptions
{
    internal string Issuer { get; set; } = "";
}

// Run at authentication dispatch, including for AllowAnonymous endpoints. Rejecting
// only in token validation would let those endpoints proceed as anonymous callers.
internal sealed class OAuthResourceAdmission(IOptionsMonitor<ResourceAdmissionOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<ResourceAdmissionOptions>(options, logger, encoder), IAuthenticationRequestHandler
{
    internal static void Register(IServiceCollection services, Uri issuer) =>
        services.AddAuthentication().AddScheme<ResourceAdmissionOptions, OAuthResourceAdmission>(
            nameof(OAuthResourceAdmission), o => o.Issuer = issuer.AbsoluteUri);

    public async Task<bool> HandleRequestAsync()
    {
        var headers = Request.Headers.Authorization;
        var bearer = headers.Select(OAuthBearer).FirstOrDefault(token => token is not null);
        if (bearer is null)
        {
            return false;
        }
        if (headers.Count != 1)
        {
            return Refuse(StatusCodes.Status401Unauthorized);
        }

        var metadata = Context.GetEndpoint()?.Metadata;
        if (metadata?.Contains(AuthSchemes.OAuthIdentityLookup) == true)
        {
            return false;
        }
        return RequiredScope(metadata) is { } scope ? await CheckAsync(scope, bearer) : Refuse(StatusCodes.Status401Unauthorized);
    }

    private static OAuthProductScope? RequiredScope(EndpointMetadataCollection? metadata) =>
        metadata?.GetMetadata<IAuthorizeData>() is not null && metadata.GetMetadata<IAllowAnonymous>() is null
        && metadata.GetOrderedMetadata<OAuthProductScope>() is [var scope] ? scope : null;

    private string? OAuthBearer(string? header)
    {
        var token = BearerAccessTokenResolver.FromHeader(header);
        return token is not null && DefaultAuthSchemeSelector.ExtractIssuerFromToken(token) == Options.Issuer ? token : null;
    }

    private async Task<bool> CheckAsync(OAuthProductScope scope, string bearer)
    {
        Context.Features.Set(scope);
        var validated = await Context.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        if (!validated.Succeeded || validated.Principal is null || validated.Properties?.GetTokenValue("access_token") != bearer)
        {
            return Refuse(StatusCodes.Status401Unauthorized);
        }
        if (!ProductGrant.Contains(bearer, scope.Name))
        {
            Response.Headers.WWWAuthenticate = $"Bearer error=\"insufficient_scope\", scope=\"{scope.Name}\"";
            return Refuse(StatusCodes.Status403Forbidden);
        }
        return !HasProductAccess(validated.Principal) && Refuse(StatusCodes.Status403Forbidden);
    }

    private static bool HasProductAccess(ClaimsPrincipal principal)
    {
        var rights = principal.Identities.OfType<AuthorizedIdentity>().FirstOrDefault();
        return rights is { IsHydrated: true, TenantId: > 0, UserId: not null }
            && principal.Identity is ClaimsIdentity token && !CarriesAuthority(token) && token.FindFirst(ClaimNames.UserId)?.Value == rights.UserId
            && token.FindFirst(ClaimNames.TenantId)?.Value == rights.TenantId.ToString(CultureInfo.InvariantCulture)
            && (rights.IsAdmin || rights.Permissions.Contains(Actions.Access.API));
    }

    // Only the hydrated identity supplies roles/permissions to downstream endpoint checks.
    private static bool CarriesAuthority(ClaimsIdentity token) =>
        _authorityClaims.Any(type => token.FindFirst(type) is not null);

    private static readonly string[] _authorityClaims =
    [
        ClaimNames.Permission, ClaimNames.Role, ClaimTypes.Role, ClaimNames.IsAdmin,
        ClaimNames.Hydrated, ClaimNames.EndatixUserId, ClaimNames.Actor
    ];

    private bool Refuse(int status)
    {
        Response.StatusCode = status;
        if (status == StatusCodes.Status401Unauthorized)
        {
            Response.Headers.WWWAuthenticate = "Bearer";
        }
        return true;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());
}
