using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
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
        return new(new SingleAttempt(db).ExecuteAsync(() => handler.HandleAsync(context).AsTask()));
    }

    private sealed class SingleAttempt(DbContext db) : ExecutionStrategy(db, 0, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => false;
    }
}
