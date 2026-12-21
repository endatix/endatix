using System.Diagnostics;

namespace Endatix.Modules.Jobs.Runtime;

/// <summary>
/// The tracing source job execution is reported on, and the tag names the module's spans and metrics share.
/// </summary>
internal static class BackgroundJobsTelemetry
{
    public const string ActivitySourceName = JobsModule.ActivitySourceName;

    /// <summary>The tag every job span and metric carries its job type in.</summary>
    public const string JobTypeTag = "endatix.job.type";

    private const string ExecuteActivityName = "background_job.execute";

    private const string DEAD_LETTER_ACTIVITY_NAME = "background_job.dead_letter";

    private static readonly ActivitySource _activitySource = new(ActivitySourceName);

    /// <summary>
    /// Starts the activity one attempt runs inside, as a child of the trace stored on the row when it parses as
    /// W3C, so the enqueue and the execution read as one trace across the queue's gap. The scheduler would only
    /// link the two, which leaves the execution an orphan trace. A row whose trace is missing or unusable is
    /// traced on its own, because losing the parent is not a reason to lose the span. Returns
    /// <see langword="null"/> when nothing listens to the source.
    /// </summary>
    public static Activity? StartExecution(ClaimedJob job) => Start(ExecuteActivityName, job);

    /// <summary>
    /// Starts the activity a dead-lettered job's handlers run inside, in the job's stored trace as an attempt is, so
    /// what they log or enqueue stays in that trace.
    /// </summary>
    public static Activity? StartDeadLetter(ClaimedJob job) => Start(DEAD_LETTER_ACTIVITY_NAME, job);

    private static Activity? Start(string name, ClaimedJob job)
    {
        var parent = job.TraceId is { Length: > 0 } traceId
            && ActivityContext.TryParse(traceId, traceState: null, isRemote: true, out var storedTrace)
            ? storedTrace
            : default;

        return _activitySource.StartActivity(
            name,
            ActivityKind.Consumer,
            parent,
            tags:
            [
                new("endatix.job.id", job.Id),
                new(JobTypeTag, job.JobType),
                new("endatix.job.attempt", job.AttemptCount),
            ]);
    }
}
