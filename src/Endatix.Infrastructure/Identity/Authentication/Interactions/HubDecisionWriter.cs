using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity.OAuth;
using OpenIddict.Abstractions;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class HubDecisionWriter(InteractionStore store, ConsentProof proof, DeviceVerification devices)
{
    internal async Task<Result<ConsentReceipt>> RecordAsync(OAuthInteraction row, (NativeConsentLogin Login, ConsentChoice Choice) input, CancellationToken ct)
    {
        if (!Permitted(input.Choice, row) || proof.Verify(input.Login, row, input.Choice) is not { } verified)
        {
            return Result.Forbidden();
        }

        var resume = row.BrowserRequest is null ? null : OAuthInteraction.RandomHandle();
        row.Decide(input.Login.Session, verified, resume);
        await store.SaveDecisionAsync(ct);
        if (row.DeviceTokenId is not null && !await devices.ApplyAsync(row, ct))
        {
            return Result.Conflict("Device decision is no longer available.");
        }

        return new ConsentReceipt(row.Handle, row.Binding, row.Decision!, row.Flow, resume);
    }

    private static bool Permitted(ConsentChoice choice, OAuthInteraction row) =>
        choice.Decision is "allow" or "deny" && (choice.ApprovedScopes is [] || (choice.Decision == "allow"
            && row.RenewalRequested && choice.ApprovedScopes is [OpenIddictConstants.Scopes.OfflineAccess]));
}
