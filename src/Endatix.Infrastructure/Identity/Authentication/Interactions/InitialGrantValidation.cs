using System.Globalization;
using System.Security.Claims;
using Endatix.Core.Abstractions;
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

    internal Task<bool> AllowsAsync(HandleTokenRequestContext context, ClaimsPrincipal principal)
    {
        if (context.Request.IsRefreshTokenGrantType())
        {
            return Task.FromResult(true);
        }

        if (store is null)
        {
            return Task.FromResult(context.Request.IsAuthorizationCodeGrantType() && principal.FindFirst(INTERACTION_CLAIM) is null);
        }

        return HoldDecisionAsync(context, principal);
    }

    private async Task<bool> HoldDecisionAsync(HandleTokenRequestContext context, ClaimsPrincipal principal)
    {
        var row = await DecisionAsync(principal.FindAll(INTERACTION_CLAIM).ToArray(), context.CancellationToken);
        if (row is null || !MatchesGrant(principal, row) || !MatchesFlow(context, row))
        {
            return false;
        }

        _deadline = await store!.HoldApproverAsync(row, context.CancellationToken);
        return _deadline.HasValue;
    }

    private Task<OAuthInteraction?> DecisionAsync(Claim[] markers, CancellationToken ct) =>
        markers is [{ Value: { Length: 64 } id }] && id.All(char.IsAsciiHexDigitUpper)
            ? store!.Unexpired.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id && i.Decision == "allow", ct)
            : Task.FromResult<OAuthInteraction?>(null);

    private static bool MatchesGrant(ClaimsPrincipal principal, OAuthInteraction row) =>
        row.AssertionId.HasValue && principal.GetClaim(Claims.Subject) == row.UserId.ToString(CultureInfo.InvariantCulture)
        && principal.GetClaim(ClaimNames.TenantId) == row.TenantId.ToString(CultureInfo.InvariantCulture)
        && principal.GetPresenters().SequenceEqual([row.ClientId]) && principal.GetResources().SequenceEqual([row.Resource])
        && principal.GetScopes().SequenceEqual(row.RenewalApproved ? [Scopes.OfflineAccess] : Array.Empty<string>());

    private static bool MatchesFlow(HandleTokenRequestContext context, OAuthInteraction row) =>
        context.Request.IsAuthorizationCodeGrantType() ? row.BrowserRequest is not null && row.Completed
        : context.Request.IsDeviceCodeGrantType() && row.BrowserRequest is null && row.DeviceTokenId is not null
          && context.DeviceCodePrincipal?.GetTokenId() == row.DeviceTokenId;
}
