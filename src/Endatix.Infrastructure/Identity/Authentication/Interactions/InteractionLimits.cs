using System.Threading.RateLimiting;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class InteractionLimits(TimeProvider clock, OAuthPairing pairing) : IDisposable
{
    private readonly PartitionedRateLimiter<string> _requests = PartitionedRateLimiter.Create<string, string>(key =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        }));

    internal DateTimeOffset Now => clock.GetUtcNow();
    internal bool ProductsEnabledFor(string client, string resource) => pairing.ProductScopesEnabled
        && client == Data.Config.AppIdentity.OAuthCliRegistration.CLIENT && resource == pairing.Resource.AbsoluteUri;

    internal IQueryable<OAuthInteraction> Unexpired(IQueryable<OAuthInteraction> interactions)
    {
        var now = Now.UtcDateTime;
        return interactions.Where(i => i.Issuer == pairing.Issuer.AbsoluteUri && i.Resource == pairing.Resource.AbsoluteUri && i.ExpiresAt > now);
    }

    internal bool Admit(string key)
    {
        using var lease = _requests.AttemptAcquire(key);
        return lease.IsAcquired;
    }

    public void Dispose() => _requests.Dispose();
}
