using Endatix.Core.Abstractions.BackgroundJobs;

namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

/// <summary>
/// Runs one <see cref="OutboxWorkCase"/> for one handler on a contract host and says what broke it: an empty list is
/// a pass. The contract test expects none, and the self-test expects some from a handler built to break the case.
/// </summary>
internal static class OutboxWorkCases
{
    private static readonly IReadOnlySet<string> _nothingIgnored = new HashSet<string>();
    private static readonly IReadOnlySet<string> _outboxIgnored = new HashSet<string> { "\"public\".\"OutboxMessages\"", "\"dbo\".\"OutboxMessages\"" };

    public static Task<IReadOnlyList<string>> RunAsync(
        OutboxWorkCase outboxCase,
        ContractHost host,
        IOutboxWorkScenario scenario,
        CancellationToken cancellationToken) => outboxCase switch
        {
            OutboxWorkCase.DeliveredTwice => DeliveredTwiceAsync(host, scenario, cancellationToken),
            OutboxWorkCase.RunTwice => RunTwiceAsync(host, scenario, cancellationToken),
            OutboxWorkCase.ShutdownMidRun => ShutdownMidRunAsync(host, scenario, cancellationToken),
            OutboxWorkCase.PermanentError => PermanentErrorAsync(host, scenario, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(outboxCase), outboxCase, null),
        };

    /// <summary>The messages are delivered, made pending again and delivered again: the second delivery does nothing.</summary>
    private static async Task<IReadOnlyList<string>> DeliveredTwiceAsync(ContractHost host, IOutboxWorkScenario scenario, CancellationToken cancellationToken)
    {
        await scenario.RaiseAsync(host, cancellationToken);
        var messages = await host.PendingMessagesAsync(cancellationToken);
        await host.DeliverAsync(cancellationToken);
        var once = await host.SideEffectsAsync(_outboxIgnored, cancellationToken);
        var jobsOnce = (await host.JobsAsync(scenario.JobType, cancellationToken)).Count;
        if (jobsOnce == 0)
        {
            return [$"the scenario's messages enqueued no {scenario.JobType} job"];
        }

        await host.MakePendingAgainAsync(messages, cancellationToken);
        await host.DeliverAsync(cancellationToken);

        List<string> violations = [.. once.ChangesIn(await host.SideEffectsAsync(_outboxIgnored, cancellationToken)).Select(change => $"the second delivery changed {change}")];
        var jobsTwice = (await host.JobsAsync(scenario.JobType, cancellationToken)).Count;
        if (jobsTwice != jobsOnce)
        {
            violations.Add($"the second delivery enqueued {jobsTwice - jobsOnce} more {scenario.JobType} job(s)");
        }

        return violations;
    }

    /// <summary>
    /// The job runs, and then runs again in a new scope, as the next attempt does when the first one's outcome was
    /// lost: the second run succeeds and changes nothing.
    /// </summary>
    private static async Task<IReadOnlyList<string>> RunTwiceAsync(ContractHost host, IOutboxWorkScenario scenario, CancellationToken cancellationToken)
    {
        await scenario.RaiseAsync(host, cancellationToken);
        host.Probe.SnapshotAround(scenario.JobType, () => host.SideEffectsAsync(_nothingIgnored, CancellationToken.None));
        await host.DeliverAsync(cancellationToken);
        var first = host.Probe.RunsOf(scenario.JobType).First();
        if (first.Before!.ChangesIn(first.After!).Count == 0)
        {
            return [$"the first {scenario.JobType} run changed nothing, so a second run proves nothing; give the scenario work"];
        }

        var once = await host.SideEffectsAsync(_nothingIgnored, cancellationToken);
        var again = await host.RunAgainAsync(first, cancellationToken);
        List<string> violations = [.. once.ChangesIn(await host.SideEffectsAsync(_nothingIgnored, cancellationToken)).Select(change => $"the second run changed {change}")];
        if (!again.IsSuccess)
        {
            violations.Add($"the second run returned {again.Status}");
        }

        return violations;
    }

    /// <summary>
    /// A clean run counts the handler's boundaries; a second run is stopped at its last one: the run ends cancelled,
    /// its attempt is not recorded, and nothing logs a warning or an error.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ShutdownMidRunAsync(ContractHost host, IOutboxWorkScenario scenario, CancellationToken cancellationToken)
    {
        await scenario.RaiseAsync(host, cancellationToken);
        await host.DeliverAsync(cancellationToken);
        var boundaries = host.Probe.RunsOf(scenario.JobType).First().Boundaries;
        await scenario.RaiseAsync(host, cancellationToken);
        var warningsBefore = host.Probe.UnattributedWarnings.Count;
        host.Probe.StopAt(scenario.JobType, boundaries, host.StopJobs);

        await Record.ExceptionAsync(() => host.DeliverAsync(cancellationToken));

        if (host.Probe.RunsOf(scenario.JobType).Skip(1).FirstOrDefault() is not { } stopped)
        {
            return [$"the second {scenario.JobType} job never ran"];
        }

        var row = (await host.JobsAsync(scenario.JobType, cancellationToken)).Single(job => job.Id == stopped.Context.JobId);
        List<string> violations = [.. stopped.Warnings.Select(warning => $"the stopped run logged {warning}")];
        violations.AddRange(host.Probe.UnattributedWarnings.Skip(warningsBefore).Select(warning => $"the stop logged {warning}"));
        if (stopped.Boundaries < boundaries)
        {
            violations.Add($"the stopped run crossed {stopped.Boundaries} of the clean run's {boundaries} boundaries, so the host never stopped in it");
        }

        if (stopped.Thrown is not OperationCanceledException)
        {
            violations.Add($"the stopped run {stopped.Outcome}, not a cancellation");
        }

        if (row.Status != JobStatus.Processing || row.ErrorMessage is not null)
        {
            violations.Add($"the stopped attempt was recorded as {row.Status}: {row.ErrorMessage}");
        }

        return violations;
    }

    /// <summary>Every job of the handler's type fails on its first attempt.</summary>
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
        ];
    }
}
