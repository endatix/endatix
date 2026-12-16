using Endatix.Outbox.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Endatix.IntegrationTests;

/// <summary>
/// A test host's background work: its outbox relay and its jobs scheduler. Every test host starts with both off, so
/// what one test leaves behind cannot run while the next test resets the database. A test that needs them starts
/// them, and stops them before it ends.
/// </summary>
internal sealed class BackgroundWork(IServiceProvider services, OutboxRelaySwitch relay, JobsSchedulerSwitch scheduler)
{
    // Long enough for an import batch a test left running to finish; a stop that takes longer is a hang to report.
    private static readonly TimeSpan StopPatience = TimeSpan.FromSeconds(90);

    // Each round delivers what the last round's jobs raised and fires the retries it scheduled. Past this many, jobs keep
    // being given a new trigger, as one whose outcome can never be written is.
    private const int MAX_ROUNDS = 50;

    // Not the relay's own instance id, so a lease this delivery takes is never mistaken for one of the relay's.
    private const string DeliveringInstance = "integration-test-delivery";

    private readonly OutboxJobFirings _outboxJobs = new(services);

    /// <summary>The background work of the host <paramref name="hostServices"/> belongs to.</summary>
    public static BackgroundWork Of(IServiceProvider hostServices) => hostServices.GetRequiredService<BackgroundWork>();

    /// <summary>How many times this host's outbox relay has asked whether to run.</summary>
    public int RelayChecks => relay.Checks;

    /// <summary>Whether a test has started this host's relay or scheduler and not stopped it.</summary>
    public bool IsOn => relay.IsOn || scheduler.IsOn;

    /// <summary>Starts the relay and the jobs scheduler, for a host whose tests exercise both together.</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        StartRelay();
        return StartJobsAsync(cancellationToken);
    }

    /// <summary>
    /// Starts the jobs scheduler alone; outbox messages stay pending. Triggers whose job rows a reset removed are
    /// dropped first, so the scheduler runs only jobs of this test's database state.
    /// </summary>
    public Task StartJobsAsync(CancellationToken cancellationToken) => scheduler.RunAsync(cancellationToken);

    /// <summary>Starts the outbox relay alone; jobs stay queued.</summary>
    public void StartRelay() => relay.TurnOn();

    /// <summary>
    /// Turns the relay and the scheduler off, then returns once the relay batch and the jobs already running have
    /// finished. Both are off before anything is awaited that <paramref name="cancellationToken"/> or the patience can
    /// cut short, so a stop that gives up waiting still leaves nothing new to run. Stopping what is already stopped
    /// returns at once.
    /// </summary>
    /// <exception cref="TimeoutException">Background work was still running after <see cref="StopPatience"/>.</exception>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var relayIdle = relay.TurnOffAsync();
        await scheduler.StandbyAsync();

        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(StopPatience);
        try
        {
            await Task.WhenAll(relayIdle.WaitAsync(patience.Token), scheduler.WaitUntilIdleAsync(patience.Token));
        }
        catch (OperationCanceledException timedOut) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The test host's background work was still running {StopPatience.TotalSeconds:0} s after it was told to stop.",
                timedOut);
        }
    }

    /// <summary>
    /// Hands every pending message in the host's outbox to its subscribers' jobs, and runs those jobs, in this call, as
    /// the relay and the scheduler would. Returns when no message is left to claim and no job of a subscriber is left to
    /// fire; a retry fires at once rather than after its backoff. A job that did not complete fails the call, and so does
    /// one the call's messages enqueued that it could not fire, such as one whose trigger only the scheduler may fire.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The call holds a lease on the relay switch while it runs, so a stop waits for it as for a relay tick. When the
    /// store or the publisher throws (a message the fan-out refuses, or the handler of a host that delivers inline), the
    /// call fails with that exception. The message it failed on, and the rest of its batch, are given back to the outbox
    /// first, due at once, so a later delivery claims them rather than waiting out their lease. The store has no plain
    /// release, so each counts one attempt; giving back one that was marked sent after all does nothing, since the mark
    /// released its lease.
    /// </para>
    /// <para>
    /// While the host's scheduler runs, it is kept from the subscribers' job types for the length of the call, so only
    /// the call fires them.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// A subscriber's job did not complete, or was left unfinished without firing. Or the host's relay is on, or a relay tick from before a stop that gave up
    /// waiting is still part-way through its batch: either holds messages this call cannot claim, so it could return
    /// while one is unhandled.
    /// </exception>
    public async Task DeliverOutboxOnceAsync(CancellationToken cancellationToken)
    {
        using var delivery = relay.TryEnterDelivery() ?? throw new InvalidOperationException(
            "The host's outbox relay is on or still in a batch; stop its background work before delivering the outbox in the test.");
        await using var held = await scheduler.HoldAsync(_outboxJobs.JobTypes, cancellationToken);

        var options = services.GetRequiredService<IOptions<OutboxOptions>>().Value;
        var newestBefore = await _outboxJobs.NewestJobIdAsync(cancellationToken);
        HashSet<long> fired = [];
        var delivered = 0;
        IReadOnlyList<long> firedNow = [];
        for (var round = 1; round <= MAX_ROUNDS; round++)
        {
            delivered = await DeliverPendingAsync(options, cancellationToken);
            firedNow = await _outboxJobs.FireAllOnceAsync(cancellationToken);
            fired.UnionWith(firedNow);
            if (delivered == 0 && firedNow.Count == 0)
            {
                await _outboxJobs.EnsureCompletedAsync(fired, cancellationToken);
                await _outboxJobs.EnsureNoneLeftSinceAsync(newestBefore, cancellationToken);
                return;
            }
        }

        throw new InvalidOperationException(
            $"The outbox still had work after {MAX_ROUNDS} rounds: the last delivered {delivered} message(s) and fired " +
            $"{firedNow.Count} job(s); {await _outboxJobs.DescribeUnfinishedAsync(firedNow, cancellationToken)}");
    }

    private async Task<int> DeliverPendingAsync(OutboxOptions options, CancellationToken cancellationToken)
    {
        var total = 0;
        int delivered;
        do
        {
            delivered = await DeliverBatchAsync(options, cancellationToken);
            total += delivered;
        }
        while (delivered > 0);

        return total;
    }

    private async Task<int> DeliverBatchAsync(OutboxOptions options, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IOutboxClaimStore>();
        var publisher = scope.ServiceProvider.GetRequiredService<IIntegrationEventPublisher>();
        var batch = await store.ClaimBatchAsync(DeliveringInstance, options.Lease, options.BatchSize, cancellationToken);
        for (var index = 0; index < batch.Count; index++)
        {
            try
            {
                await publisher.PublishAsync(batch[index], cancellationToken);
                await store.MarkSentAsync(batch[index], DeliveringInstance, cancellationToken);
            }
            catch (Exception failure)
            {
                await GiveBackAsync(store, batch.Skip(index), failure);
                throw;
            }
        }

        return batch.Count;
    }

    // Each message is given back on its own, so one that cannot be still leaves the rest claimable. A failure to give one
    // back is kept on the delivery's exception rather than thrown in its place: the delivery's failure is the finding.
    // It is given back due a second ago rather than now: on SQL Server the store binds timestamps as datetime, whose
    // 1/300 s rounding can store "now" a fraction of a millisecond after the next claim's "now".
    private static async Task GiveBackAsync(
        IOutboxClaimStore store,
        IEnumerable<IOutboxMessage> messages,
        Exception deliveryFailure)
    {
        var due = DateTimeOffset.UtcNow.AddSeconds(-1);
        foreach (var message in messages)
        {
            try
            {
                await store.RescheduleAsync(message, due, DeliveringInstance, CancellationToken.None);
            }
            catch (Exception giveBackFailure)
            {
                deliveryFailure.Data[$"Outbox message {message.Id} not given back"] = giveBackFailure.Message;
            }
        }
    }
}
