using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.Outbox;

namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

/// <summary>
/// Runs one <see cref="OutboxWorkCase"/> for one handler on a contract host and says what broke it: an empty list is
/// a pass. The contract test expects none, and the self-test expects some from a handler built to break the case.
/// </summary>
internal static class OutboxWorkCases
{
    private static readonly IReadOnlySet<string> _nothingIgnored = new HashSet<string>();
    private static readonly IReadOnlySet<string> _handlerNeverReached = new HashSet<string>
    {
        OutboxJobFailures.MessageGone,
        OutboxJobFailures.WrongScope,
        OutboxJobFailures.OtherTenant,
    };
    private static readonly IReadOnlySet<string> _outboxIgnored = new HashSet<string> { "\"public\".\"OutboxMessages\"", "\"dbo\".\"OutboxMessages\"" };

    /// <summary>The check of <paramref name="outboxCase"/>: it runs the case for a scenario on a host.</summary>
    public static Func<ContractHost, IOutboxWorkScenario, CancellationToken, Task<IReadOnlyList<string>>> For(OutboxWorkCase outboxCase) =>
        outboxCase switch
        {
            OutboxWorkCase.DeliveredTwice => DeliveredTwiceAsync,
            OutboxWorkCase.RunTwice => RunTwiceAsync,
            OutboxWorkCase.ShutdownMidRun => ShutdownMidRunAsync,
            OutboxWorkCase.PermanentError => PermanentErrorAsync,
            _ => throw new ArgumentOutOfRangeException(nameof(outboxCase), outboxCase, null),
        };

    /// <summary>The messages are delivered, made pending again and delivered again: the second delivery does nothing.</summary>
    private static async Task<IReadOnlyList<string>> DeliveredTwiceAsync(ContractHost host, IOutboxWorkScenario scenario, CancellationToken cancellationToken)
    {
        await scenario.RaiseAsync(host, cancellationToken);
        var messages = await host.PendingMessagesAsync(cancellationToken);
        var (first, refused) = await RunWithWorkAsync(host, scenario.JobType, cancellationToken);
        if (refused is not null)
        {
            return [refused];
        }

        var once = await host.SideEffectsAsync(_outboxIgnored, cancellationToken);
        var jobsOnce = (await host.JobsAsync(scenario.JobType, cancellationToken)).Count;
        var runsOnce = host.Probe.Runs.Count;

        await host.MakePendingAgainAsync(messages, cancellationToken);
        await host.DeliverAsync(cancellationToken);

        var ranAgain = string.Join(", ", host.Probe.Runs.Skip(runsOnce).Select(run => run.Context.JobType).Distinct());
        List<string> violations = [.. once.ChangesIn(await host.SideEffectsAsync(_outboxIgnored, cancellationToken)).Select(change => $"the second delivery changed {change}")];
        var jobsTwice = (await host.JobsAsync(scenario.JobType, cancellationToken)).Count;
        if (jobsTwice != jobsOnce)
        {
            violations.Add($"the second delivery enqueued {jobsTwice - jobsOnce} more {scenario.JobType} job(s)");
        }

        return [.. violations.Select(violation => $"{violation} (jobs the second delivery ran: {(ranAgain.Length == 0 ? "none" : ranAgain)})")];
    }

    /// <summary>
    /// The job runs, and then runs again in a new scope, as the next attempt does when the first one's outcome was
    /// lost: the second run succeeds and changes nothing, jobs included.
    /// </summary>
    private static async Task<IReadOnlyList<string>> RunTwiceAsync(ContractHost host, IOutboxWorkScenario scenario, CancellationToken cancellationToken)
    {
        await scenario.RaiseAsync(host, cancellationToken);
        var (first, refused) = await RunWithWorkAsync(host, scenario.JobType, cancellationToken);
        if (refused is not null)
        {
            return [refused];
        }

        var once = await host.SideEffectsAsync(_nothingIgnored, cancellationToken);
        var jobsOnce = await host.JobCountAsync(cancellationToken);
        var again = await host.RunAgainAsync(first!, cancellationToken);
        List<string> violations = [.. once.ChangesIn(await host.SideEffectsAsync(_nothingIgnored, cancellationToken)).Select(change => $"the second run changed {change}")];
        if (await host.JobCountAsync(cancellationToken) is var jobsTwice && jobsTwice != jobsOnce)
        {
            violations.Add($"the second run enqueued {jobsTwice - jobsOnce} job(s)");
        }

        if (again is not JobOutcome.Succeeded)
        {
            violations.Add($"the second run returned {again}");
        }

        return violations;
    }

    /// <summary>
    /// A clean run counts the handler's boundaries; a second run is stopped at its last one: the run ends cancelled or
    /// done, its attempt is not recorded as failed, and nothing logs a warning or an error.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ShutdownMidRunAsync(ContractHost host, IOutboxWorkScenario scenario, CancellationToken cancellationToken)
    {
        await scenario.RaiseAsync(host, cancellationToken);
        var (clean, refused) = await RunWithWorkAsync(host, scenario.JobType, cancellationToken);
        if (refused is not null)
        {
            return [refused];
        }

        await scenario.RaiseAsync(host, cancellationToken);
        var logsBefore = host.Host.Logs.Entries.Count;
        host.Probe.StopAt(scenario.JobType, clean!.Boundaries, host.StopJobs);
        (var stopped, refused) = await RunOnceAsync(host, scenario.JobType, async () => await Record.ExceptionAsync(() => host.DeliverAsync(cancellationToken)));
        if (stopped is null)
        {
            return [refused!];
        }

        var row = (await host.JobsAsync(scenario.JobType, cancellationToken)).Single(job => job.Id == stopped.Context.JobId);
        return
        [
            .. host.Host.Logs.Entries.Skip(logsBefore).Select(entry => $"the stop logged {entry.Level}: {entry.Message}"),
            .. StoppedRunViolations(clean!, stopped, row),
        ];
    }

    private static List<string> StoppedRunViolations(JobRun clean, JobRun stopped, JobRow row)
    {
        List<string> violations = [];
        if (!stopped.Stopped)
        {
            violations.Add($"the host never stopped during the run: it crossed {stopped.Boundaries} of the clean run's {clean.Boundaries} boundaries");
        }

        if (OutcomeViolation(clean, stopped) is { } outcome)
        {
            violations.Add(outcome);
        }

        if (row.Status is JobStatus.Retrying or JobStatus.Failed or JobStatus.DeadLettered || row.ErrorMessage is not null)
        {
            violations.Add($"the stopped attempt was recorded as {row.Status}: {row.ErrorMessage}");
        }

        return violations;
    }

    private static string? OutcomeViolation(JobRun clean, JobRun stopped)
    {
        if (stopped.Thrown is not (null or OperationCanceledException) || stopped.Returned is not (null or JobOutcome.Succeeded))
        {
            return $"the stopped run {stopped.Outcome}, not a cancellation";
        }

        if (stopped.Returned is not JobOutcome.Succeeded)
        {
            return null;
        }

        // The runner records a success during a stop as done, so a run that swallowed the stop loses its work for good.
        var (missing, extra) = RunDelta.Compare(RunDelta.Of(clean), RunDelta.Of(stopped));
        return missing.Count + extra.Count == 0
            ? null
            : $"the stopped run reported done without its work: it lacks [{string.Join("; ", missing)}] and adds [{string.Join("; ", extra)}] against the clean run";
    }

    /// <summary>
    /// Every job of the handler's type ends <c>Failed</c> on its first attempt, which only a handler that returned
    /// <see cref="JobOutcome.Failed"/> makes it, with that outcome's reason as its error.
    /// </summary>
    private static async Task<IReadOnlyList<string>> PermanentErrorAsync(ContractHost host, IOutboxWorkScenario scenario, CancellationToken cancellationToken)
    {
        await scenario.RaisePermanentErrorAsync(host, cancellationToken);
        var before = (await host.JobsAsync(scenario.JobType, cancellationToken)).Count;

        await Record.ExceptionAsync(() => host.DeliverAsync(cancellationToken));

        var jobs = (await host.JobsAsync(scenario.JobType, cancellationToken)).Skip(before).ToList();
        if (jobs.Count == 0)
        {
            return [$"the permanent error enqueued no {scenario.JobType} job"];
        }

        return
        [
            .. jobs
                .Where(job => job.Status != JobStatus.Failed || job.AttemptCount != 1)
                .Select(job => $"job {job.Id} ended {job.Status} after {job.AttemptCount} attempt(s): {job.ErrorMessage}"),
            .. jobs
                .Where(job => job.ErrorMessage is { } error && _handlerNeverReached.Contains(error))
                .Select(job => $"the permanent error never reached the handler: job {job.Id} failed with {job.ErrorMessage}"),
            .. jobs
                .Select(job => (Job: job, Run: host.Probe.RunsOf(scenario.JobType).LastOrDefault(run => run.Context.JobId == job.Id)))
                .Where(pair => pair.Run?.Returned is not JobOutcome.Failed { Reason: var reason } || reason != pair.Job.ErrorMessage)
                .Select(pair => $"job {pair.Job.Id} recorded '{pair.Job.ErrorMessage}' but its handler {pair.Run?.Outcome ?? "never ran"}"),
        ];
    }

    /// <summary>
    /// Delivers with the job type's next run watched, and returns that run, or why there is not exactly one: a case
    /// reads the run it caused, never an earlier one or one of two.
    /// </summary>
    private static async Task<(JobRun? Run, string? NotOne)> RunOnceAsync(ContractHost host, string jobType, Func<Task> deliver)
    {
        var runsBefore = host.Probe.RunsOf(jobType).Count();
        host.Probe.SnapshotAround(jobType, () => host.SideEffectsAsync(_nothingIgnored, CancellationToken.None));
        await deliver();
        var runs = host.Probe.RunsOf(jobType).Skip(runsBefore).ToList();
        return runs.Count == 1
            ? (runs[0], null)
            : (null, $"the delivery ran {runs.Count} {jobType} job(s); the case needs exactly one");
    }

    /// <summary>As <see cref="RunOnceAsync"/>, and refuses a run that changed nothing: a case on it proves nothing.</summary>
    private static async Task<(JobRun? Run, string? Refused)> RunWithWorkAsync(ContractHost host, string jobType, CancellationToken cancellationToken)
    {
        var (run, notOne) = await RunOnceAsync(host, jobType, () => host.DeliverAsync(cancellationToken));
        if (run is null)
        {
            return (null, notOne);
        }

        return run.Before!.ChangesIn(run.After!).Count == 0
            ? (null, $"the {jobType} run changed nothing, so the case proves nothing; give the scenario work")
            : (run, null);
    }
}
