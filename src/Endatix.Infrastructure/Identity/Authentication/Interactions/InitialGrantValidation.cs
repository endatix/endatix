using System.Globalization;
using System.Security.Claims;
using Endatix.Core.Abstractions;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class InitialGrantValidation(ILoginSessions sessions, InteractionStore? store = null)
{
    internal const string INTERACTION_CLAIM = "endatix_consent_interaction";
    private DateTime? _deadline;
    internal bool SupportsNativeSessions => sessions is LoginSessions;
    internal bool MayCommit => _deadline is null || store!.Now < _deadline;
    internal IssuerScopes? ProductGrant { get; private set; }

    internal Task<bool> AllowsAsync(HandleTokenRequestContext context, ClaimsPrincipal principal)
    {
        if (!ReadGrant(principal))
        {
            return Task.FromResult(false);
        }

        if (context.Request.IsRefreshTokenGrantType())
        {
            return ProductGrant is null ? Task.FromResult(true) : CanRenewAsync(principal, ProductGrant, context.CancellationToken);
        }

        if (store is null)
        {
            return Task.FromResult(ProductGrant is null && context.Request.IsAuthorizationCodeGrantType() && principal.FindFirst(INTERACTION_CLAIM) is null);
        }

        return HoldDecisionAsync(context, principal);
    }

    private bool ReadGrant(ClaimsPrincipal principal)
    {
        var markers = principal.FindAll(IssuerScopes.PROTECTED_GRANT).ToArray();
        if (markers.Length == 0)
        {
            return principal.GetScopes().All(scope => scope == Scopes.OfflineAccess);
        }

        if (markers is not [{ Value: var text }] || text.Length > IssuerScopes.MAX_TEXT + 3 || !text.StartsWith("v1:", StringComparison.Ordinal))
        {
            return false;
        }

        ProductGrant = IssuerScopes.Parse(text[3..]);
        return ProductGrant is not null && ProductGrant.SameMembers(principal.GetScopes());
    }

    private Task<bool> CanRenewAsync(ClaimsPrincipal principal, IssuerScopes grant, CancellationToken ct) =>
        store is not null && grant.Renewal && principal.GetPresenters() is [var client] && principal.GetResources() is [var resource]
            ? store.RegisteredAsync((client, resource, Permissions.GrantTypes.RefreshToken), grant, ct) : Task.FromResult(false);

    private async Task<bool> HoldDecisionAsync(HandleTokenRequestContext context, ClaimsPrincipal principal)
    {
        var row = await DecisionAsync(principal.FindAll(INTERACTION_CLAIM).ToArray(), context.CancellationToken);
        if (row is null || !MatchesGrant(principal, row) || !MatchesFlow(context, row))
        {
            return false;
        }
        if (row.ApprovedScopeText != ProductGrant?.Text || !await store!.AvailableAsync(row, context.CancellationToken))
        {
            return false;
        }

        _deadline = await store.HoldApproverAsync(row, context.CancellationToken);
        return _deadline.HasValue;
    }

    private Task<OAuthInteraction?> DecisionAsync(Claim[] markers, CancellationToken ct)
    {
        if (markers is not [{ Value: var id }])
        {
            return Task.FromResult<OAuthInteraction?>(null);
        }

        if (ProductGrant is not null)
        {
            if (!id.StartsWith(IssuerScopes.PROVENANCE_PREFIX, StringComparison.Ordinal))
            {
                return Task.FromResult<OAuthInteraction?>(null);
            }

            id = id[IssuerScopes.PROVENANCE_PREFIX.Length..];
        }
        return id.Length == 64 && id.All(char.IsAsciiHexDigitUpper)
            ? store!.Unexpired.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id && i.Decision == "allow", ct)
            : Task.FromResult<OAuthInteraction?>(null);
    }

    private static bool MatchesGrant(ClaimsPrincipal principal, OAuthInteraction row) =>
        row.AssertionId.HasValue && principal.GetClaim(Claims.Subject) == row.UserId.ToString(CultureInfo.InvariantCulture)
        && principal.GetClaim(ClaimNames.TenantId) == row.TenantId.ToString(CultureInfo.InvariantCulture)
        && principal.GetPresenters().SequenceEqual([row.ClientId]) && principal.GetResources().SequenceEqual([row.Resource])
        && row.ApprovedScopes()?.SameMembers(principal.GetScopes()) == true;

    private static bool MatchesFlow(HandleTokenRequestContext context, OAuthInteraction row) =>
        context.Request.IsAuthorizationCodeGrantType() ? row.BrowserRequest is not null && row.Completed
        : context.Request.IsDeviceCodeGrantType() && row.BrowserRequest is null && row.DeviceTokenId is not null
          && context.DeviceCodePrincipal?.GetTokenId() == row.DeviceTokenId;
}
