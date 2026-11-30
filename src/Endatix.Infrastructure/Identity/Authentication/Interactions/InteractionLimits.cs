using System.Threading.RateLimiting;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class InteractionLimits(TimeProvider clock) : IDisposable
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

    internal bool Admit(string key)
    {
        using var lease = _requests.AttemptAcquire(key);
        return lease.IsAcquired;
    }

    public void Dispose() => _requests.Dispose();
}
