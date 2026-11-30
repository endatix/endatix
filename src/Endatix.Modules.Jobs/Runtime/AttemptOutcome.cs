namespace Endatix.Modules.Jobs.Runtime;

/// <summary>How one attempt of a job ended, as the wrapper observed it.</summary>
internal enum AttemptEnd
{
    /// <summary>The handler returned success.</summary>
    Succeeded,

    /// <summary>The handler returned a failure: deterministic, never retried.</summary>
    ReturnedFailure,

    /// <summary>The handler threw, or ran past its runtime ceiling: presumed transient.</summary>
    Threw,

    /// <summary>The handler asked to be retried: the attempt counts, as a throw's does.</summary>
    RetryRequested,

    /// <summary>The handler deferred the job: it runs again later, and the attempt is given back.</summary>
    Deferred,

    /// <summary>The row was set to <c>Canceled</c> while the handler ran.</summary>
    Canceled,

    /// <summary>The host stopped waiting for the job before it ended.</summary>
    HostShutdown,

    /// <summary>The row was taken over by another attempt, or is gone, while the handler ran.</summary>
    Superseded,
}

/// <summary>What the wrapper writes to the row for an attempt.</summary>
internal enum AttemptRowWrite
{
    /// <summary>Nothing: the row keeps the status it has.</summary>
    None,
    Completed,
    Failed,
    Retrying,
    DeadLettered,

    /// <summary>The row waits for its next attempt with the attempt given back.</summary>
    Deferred,
}

/// <summary>Decides what the wrapper writes to the row for an attempt.</summary>
internal static class AttemptDecision
{
    /// <summary>
    /// Decides how an attempt is recorded. The attempts the row has spent, against the job type's attempt budget as
    /// this node is configured now, decide dead-lettering, so a budget raised while a job waits gives it the attempts
    /// it added. A deferred attempt is not spent.
    /// </summary>
    public static AttemptRowWrite Decide(AttemptEnd end, int spentAttempts, int maxAttempts) => end switch
    {
        AttemptEnd.Succeeded => AttemptRowWrite.Completed,
        AttemptEnd.ReturnedFailure => AttemptRowWrite.Failed,
        AttemptEnd.Threw or AttemptEnd.RetryRequested => RetryOrDeadLetter(spentAttempts, maxAttempts),
        AttemptEnd.Deferred => AttemptRowWrite.Deferred,
        AttemptEnd.Canceled or AttemptEnd.HostShutdown or AttemptEnd.Superseded => AttemptRowWrite.None,
        _ => throw new ArgumentOutOfRangeException(nameof(end), end, null),
    };

    private static AttemptRowWrite RetryOrDeadLetter(int spentAttempts, int maxAttempts) =>
        spentAttempts < maxAttempts ? AttemptRowWrite.Retrying : AttemptRowWrite.DeadLettered;
}
