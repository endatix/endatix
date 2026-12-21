using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Abstractions.BackgroundJobs;

/// <summary>
/// How a handler says one attempt of its job ended, and what Jobs does next. A handler that throws is treated as
/// <see cref="Retry"/> with no time.
/// </summary>
/// <remarks>
/// <list type="table">
///   <item>
///     <term><see cref="Succeeded"/></term>
///     <description>The job completes.</description>
///   </item>
///   <item>
///     <term><see cref="Failed"/></term>
///     <description>A deterministic failure: the job ends <c>Failed</c> and is never retried.</description>
///   </item>
///   <item>
///     <term><see cref="Retry"/></term>
///     <description>
///     A transient failure: the attempt counts, and the job runs again at <see cref="Retry.At"/>, or after the job
///     type's retry delay or backoff when no time is given. On the last attempt the job is dead-lettered instead.
///     </description>
///   </item>
///   <item>
///     <term><see cref="Defer"/></term>
///     <description>
///     Not now: the job runs again at <see cref="Defer.Until"/>, and the attempt is given back, so waiting on a rate
///     limit or a quota never spends the job's attempt budget.
///     </description>
///   </item>
/// </list>
/// A retry time sooner than 5 seconds from now means 5 seconds from now. A defer sooner than 5 seconds from now, to
/// now or a time past included, counts as a retry with no time.
/// </remarks>
public abstract record JobOutcome
{
    private JobOutcome()
    {
    }

    /// <summary>The reason recorded for a failure that gave none.</summary>
    public const string FAILED_WITHOUT_MESSAGE = "The job failed.";

    /// <summary>The job completed.</summary>
    public static JobOutcome Success { get; } = new Succeeded();

    /// <summary>The job completed.</summary>
    public sealed record Succeeded : JobOutcome;

    /// <summary>The job failed for good and is not retried.</summary>
    /// <param name="Reason">
    /// Why, in a sentence, as the job's row and status endpoint show it. Never secrets or raw exception text.
    /// </param>
    public sealed record Failed(string Reason) : JobOutcome;

    /// <summary>The attempt failed and counts; the job runs again unless its attempts are spent.</summary>
    /// <remarks>
    /// A time sooner than 5 seconds from now runs the job 5 seconds from now. Should the retry not be recorded, because
    /// the database was unavailable, the job is taken over by a re-fire a few seconds later as after a throw, and the
    /// time is not kept.
    /// </remarks>
    /// <param name="At">When to run again; <see langword="null"/> uses the job type's retry delay or backoff.</param>
    public sealed record Retry(DateTimeOffset? At = null) : JobOutcome;

    /// <summary>The job is not run now and runs again at <paramref name="Until"/>; the attempt is given back.</summary>
    /// <remarks>
    /// Only a time at least 5 seconds from now, the soonest a retry runs, gives the attempt back. A defer sooner than
    /// that, to now or a time past included, counts as a <see cref="Retry"/> with no time: it spends an attempt, so a
    /// handler that keeps deferring that way is dead-lettered rather than run again for ever. A defer 5 seconds or more
    /// ahead gives the attempt back however often it is returned.
    /// </remarks>
    /// <param name="Until">When to run again; at least 5 seconds from now to give the attempt back.</param>
    public sealed record Defer(DateTimeOffset Until) : JobOutcome;

    /// <summary>
    /// The outcome a <see cref="Result"/> stands for: success completes the job, and a failure fails it for good,
    /// with the result's messages joined as the reason.
    /// </summary>
    public static JobOutcome FromResult(Result result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return result.IsSuccess ? Success : new Failed(FailureMessage(result));
    }

    /// <summary>The messages of a failure <see cref="Result"/>, joined as a problem response joins them.</summary>
    private static string FailureMessage(Result result)
    {
        if (NonBlank(result.Errors) is { Count: > 0 } errors)
        {
            return string.Join('\n', errors);
        }

        if (NonBlank(result.ValidationErrors?.Select(validationError => validationError?.ErrorMessage))
            is { Count: > 0 } validationMessages)
        {
            return string.Join('\n', validationMessages);
        }

        return FAILED_WITHOUT_MESSAGE;
    }

    private static List<string> NonBlank(IEnumerable<string?>? messages) =>
        [.. (messages ?? []).OfType<string>().Where(message => !string.IsNullOrWhiteSpace(message))];
}
