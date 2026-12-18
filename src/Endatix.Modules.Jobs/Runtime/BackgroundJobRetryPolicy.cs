namespace Endatix.Modules.Jobs.Runtime;

internal static class BackgroundJobRetryPolicy
{
    /// <summary>The soonest a retry the handler asked for runs: as long after its attempt as a re-fire.</summary>
    public static readonly TimeSpan SoonestRequestedRetry = RefireDelay.Default.Value;

    /// <summary>
    /// Returns when a retry the handler asked for at <paramref name="requestedAt"/> runs: then, but never sooner than
    /// <see cref="SoonestRequestedRetry"/> from <paramref name="utcNow"/>.
    /// </summary>
    /// <remarks>
    /// The retry moves the trigger that is still firing. Should it fire again before that firing completes, the
    /// completion finds the trigger spent and deletes it with the retry's firing record, so a node lost during the
    /// retry leaves the row <c>Processing</c> with nothing to run it. The re-fire keeps its distance for the same
    /// reason. Each try at the write takes the distance again once it holds its connection, so time spent on earlier
    /// tries or waiting for a connection does not count; a wait for the trigger lock inside the try still does.
    /// </remarks>
    public static DateTime RequestedRetryAt(DateTimeOffset requestedAt, DateTime utcNow)
    {
        var soonest = utcNow + SoonestRequestedRetry;
        return requestedAt.UtcDateTime > soonest ? requestedAt.UtcDateTime : soonest;
    }

    /// <summary>
    /// Returns <paramref name="utcNow"/> plus the policy's backoff base, doubled once for every attempt before
    /// <paramref name="claimedAttempt"/> and never longer than the policy's backoff cap. The attempt count goes up
    /// when a job is claimed rather than when it fails, so the first failure is already attempt 1 and waits the
    /// base delay, not twice it.
    /// </summary>
    public static DateTime NextAttemptAt(int claimedAttempt, DateTime utcNow, BackgroundJobTypePolicy policy)
    {
        // Compared before subtracting, so an attempt of int.MinValue cannot wrap round to a huge exponent.
        var exponent = claimedAttempt <= 1 ? 0 : claimedAttempt - 1;

        // In double arithmetic the doubling overflows to infinity instead of throwing, leaving the cap as the
        // smaller of the two.
        var delaySeconds = Math.Min(
            policy.BackoffCap.TotalSeconds,
            policy.BackoffBase.TotalSeconds * Math.Pow(2, exponent));

        return utcNow.AddSeconds(delaySeconds);
    }
}
