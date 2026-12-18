namespace Endatix.Modules.Jobs.Runtime;

internal static class BackgroundJobRetryPolicy
{
    /// <summary>The soonest a retry runs: as long after its attempt as a re-fire.</summary>
    public static readonly TimeSpan SoonestRetry = RefireDelay.Default.Value;

    /// <summary>
    /// Returns when a retry due at <paramref name="dueAt"/> runs: then, but never sooner than
    /// <see cref="SoonestRetry"/> from <paramref name="utcNow"/>.
    /// </summary>
    /// <remarks>
    /// The retry moves the trigger that is still firing. Should it fire again before that firing completes, the
    /// completion finds the trigger spent and deletes it with the retry's firing record, so a node lost during the
    /// retry leaves the row <c>Processing</c> with nothing to run it. The re-fire keeps its distance for the same
    /// reason. Each try at the write takes the distance again once it holds its connection, so time spent on earlier
    /// tries or waiting for a connection does not count; a wait for the trigger lock inside the try still does.
    /// </remarks>
    public static DateTime RetryAt(DateTimeOffset dueAt, DateTime utcNow)
    {
        var soonest = utcNow + SoonestRetry;
        return dueAt.UtcDateTime > soonest ? dueAt.UtcDateTime : soonest;
    }

    /// <summary>
    /// Returns <paramref name="utcNow"/> plus the wait before the attempt after <paramref name="claimedAttempt"/>. With
    /// retry delays, that is the delay at the attempt's place in the list, or the last one past its end. Without, it is
    /// the policy's backoff base, doubled once for every attempt before <paramref name="claimedAttempt"/> and never
    /// longer than the policy's backoff cap. The attempt count goes up when a job is claimed rather than when it fails,
    /// so the first failure is already attempt 1 and waits the first delay, not the second. Either wait is then held to
    /// <see cref="SoonestRetry"/> when the retry is written.
    /// </summary>
    public static DateTime NextAttemptAt(int claimedAttempt, DateTime utcNow, BackgroundJobTypePolicy policy)
    {
        if (policy.RetryDelays is { Count: > 0 } delays)
        {
            // Compared before subtracting, as the exponent below is.
            return utcNow + delays[claimedAttempt <= 1 ? 0 : Math.Min(claimedAttempt - 1, delays.Count - 1)];
        }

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
