using Endatix.Infrastructure.Identity.Authentication.Providers;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

// Run OpenIddict's normal user-code authentication and verification handlers inside
// the Hub decision transaction. Only the JSON decision endpoint writes the HTTP reply.
internal sealed class DeviceVerification(IOpenIddictServerFactory factory, IOpenIddictServerDispatcher dispatcher, OAuthPairing pairing)
{
    internal const string BACKCHANNEL = "endatix.oauth.device-decision";

    internal async Task<bool> ApplyAsync(OAuthInteraction row, CancellationToken ct)
    {
        var tx = await VerificationTransactionAsync(row);
        var auth = new ProcessAuthenticationContext(tx) { CancellationToken = ct };
        await dispatcher.DispatchAsync(auth);
        if (auth.IsRejected || auth.UserCodePrincipal?.GetClaim(Claims.Private.DeviceCodeId) != row.DeviceTokenId)
        {
            return false;
        }

        tx.SetProperty(typeof(ProcessAuthenticationContext).FullName!, auth);
        tx.Response = new OpenIddictResponse();
        return row.Decision == "deny"
            ? await CompleteAsync(new ProcessChallengeContext(tx) { CancellationToken = ct })
            : await CompleteAsync(new ProcessSignInContext(tx) { CancellationToken = ct, Principal = OAuthAuthorization.Principal(row) });
    }

    private async Task<bool> CompleteAsync<T>(T context) where T : BaseValidatingContext
    {
        await dispatcher.DispatchAsync(context);
        return context.IsRequestHandled && !context.IsRejected;
    }

    private async Task<OpenIddictServerTransaction> VerificationTransactionAsync(OAuthInteraction row)
    {
        var tx = await factory.CreateTransactionAsync();
        tx.EndpointType = OpenIddictServerEndpointType.EndUserVerification;
        tx.BaseUri = pairing.Issuer;
        tx.RequestUri = new Uri(pairing.Issuer, "connect/verify-device");
        tx.Request = new OpenIddictRequest { UserCode = row.UserCode };
        tx.SetProperty(BACKCHANNEL, row);
        return tx;
    }
}
