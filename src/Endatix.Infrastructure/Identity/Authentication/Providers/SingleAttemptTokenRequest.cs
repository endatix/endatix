using Endatix.Infrastructure.Identity.Authentication.Interactions;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Server;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal sealed class SingleAttemptTokenRequest(AppIdentityDbContext db, IOpenIddictServerDispatcher dispatcher)
    : IOpenIddictServerHandler<ProcessRequestContext>
{
    public ValueTask HandleAsync(ProcessRequestContext context)
    {
        // Keep the entire built-in exchange, including response commit, in one EF execution
        // strategy. A transient failure with an ambiguous commit must never rerun issuance.
        var handler = new OpenIddictServerHandlers.Exchange.HandleTokenRequest(dispatcher);
        return new(new SingleConsentAttempt(db).ExecuteAsync(() => handler.HandleAsync(context).AsTask()));
    }

}
