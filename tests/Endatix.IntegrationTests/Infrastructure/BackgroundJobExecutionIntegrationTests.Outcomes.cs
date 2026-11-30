using System.Globalization;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.Modules.Jobs.Runtime;

namespace Endatix.IntegrationTests;

/// <summary>
/// The outcomes a handler can return, and the times a job can be given, through <see cref="IBackgroundJobQueue"/> on a
/// real scheduler store: a run-at time, a retry at a time the handler names, a defer that gives its attempt back, a job
/// type's retry delays, and the dead-letter handler on the last failed attempt and on a node lost during it.
/// </summary>
public sealed partial class BackgroundJobExecutionIntegrationTests
{
    // The handler asks for its time when it runs, somewhere between the enqueue and the moment the test reads the row,
    // so the row's time is checked against that window, widened by a second for clocks that disagree.
    private static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan TenMinutes = TimeSpan.FromMinutes(10);

    [Fact]
    public async Task Job_enqueued_with_a_run_at_time_waits_for_it_and_then_runs()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var invocations = new ProbeInvocations();
        await using var node = await StartNodeAsync(new(database, invocations), ct);
        var runAt = DateTimeOffset.UtcNow.AddSeconds(4);

        // Act
        var jobId = await node.EnqueueAsync(
            BackgroundJobRequest.Create(new ProbePayload(), TenantId) with { RunAt = runAt }, ct);
        var waiting = await database.ReadJobAsync(jobId, ct);
        var trigger = await database.ReadTriggerAsync(jobId, ct);
        var ranEarly = await JobsTestWait.UntilAsync(
            () => Task.FromResult(invocations.CountFor(jobId) > 0), TimeSpan.FromSeconds(2), ct);
        var row = await database.WaitForStatusAsync(jobId, JobStatus.Completed, ct);

        // Assert — the row and its trigger both say when; the job did not start before it.
        waiting!.Status.Should().Be(JobStatus.Pending);
        waiting.NextAttemptAt.Should().BeCloseTo(runAt.UtcDateTime, TimeSpan.FromMilliseconds(1));
        trigger!.NextFireTime.Should().BeCloseTo(runAt.UtcDateTime, TimeSpan.FromMilliseconds(1));
        ranEarly.Should().BeFalse();
        row.StartedAt.Should().BeOnOrAfter(runAt.UtcDateTime.AddSeconds(-1));
        invocations.CountFor(jobId).Should().Be(1);
    }

    [Fact]
    public async Task Job_whose_handler_asks_for_a_retry_at_a_time_waits_for_that_time()
    {
        // Arrange — the job type's own backoff is a second, so a wait of minutes can only be the handler's.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var invocations = new ProbeInvocations();
        await using var node = await StartNodeAsync(new(database, invocations, FastAttempts(3)), ct);
        var enqueuedAt = DateTime.UtcNow;

        // Act
        var jobId = await node.EnqueueAsync(Probe(ProbeBehaviours.RetryIn, seconds: 600), ct);
        var row = await database.WaitForStatusAsync(jobId, JobStatus.Retrying, ct);
        var trigger = await database.ReadTriggerAsync(jobId, ct);

        // Assert — the attempt counts, and the row and its trigger say the handler's time.
        row.AttemptCount.Should().Be(1);
        row.ErrorMessage.Should().Be(BackgroundJobMessages.RetryRequested);
        ShouldBeDueAfter(row.NextAttemptAt, enqueuedAt, TenMinutes);
        trigger!.NextFireTime.Should().BeCloseTo(row.NextAttemptAt, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Job_whose_handler_asks_for_a_retry_on_its_last_attempt_is_dead_lettered()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var invocations = new ProbeInvocations();
        await using var node = await StartNodeAsync(new(database, invocations, FastAttempts(2)), ct);

        // Act
        var jobId = await node.EnqueueAsync(Probe(ProbeBehaviours.RetryIn, seconds: 0), ct);
        var row = await database.WaitForStatusAsync(new ExpectedJobStatus(jobId, JobStatus.DeadLettered, RetryPatience), ct);

        // Assert
        row.AttemptCount.Should().Be(2);
        row.ErrorMessage.Should().Be(BackgroundJobMessages.RetryRequested);
        invocations.CountFor(jobId).Should().Be(2);
    }

    [Fact]
    public async Task Job_whose_handler_defers_waits_until_then_with_its_attempt_given_back()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var invocations = new ProbeInvocations();
        await using var node = await StartNodeAsync(new(database, invocations, FastAttempts(3)), ct);
        var enqueuedAt = DateTime.UtcNow;

        // Act
        var jobId = await node.EnqueueAsync(Probe(ProbeBehaviours.DeferFirst, seconds: 600), ct);
        (await JobsTestWait.UntilAsync(async () => await DeferCountAsync(database, jobId, ct) == 1, Patience, ct))
            .Should().BeTrue();
        var row = await database.ReadJobAsync(jobId, ct);
        var trigger = await database.ReadTriggerAsync(jobId, ct);

        // Assert — the row waits as Pending for the handler's time, its trigger with it, and keeps no error.
        row!.Status.Should().Be(JobStatus.Pending);
        row.AttemptCount.Should().Be(1);
        row.ErrorMessage.Should().BeNull();
        ShouldBeDueAfter(row.NextAttemptAt, enqueuedAt, TenMinutes);
        trigger!.NextFireTime.Should().BeCloseTo(row.NextAttemptAt, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Job_that_defers_and_then_fails_on_what_would_be_its_last_attempt_is_retried_not_dead_lettered()
    {
        // Arrange — two attempts, so a defer that spent one would leave the throw on the last.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var invocations = new ProbeInvocations();
        var settings = FastAttempts(2);
        settings[ProbeKey("BackoffBaseSeconds")] = "600";
        await using var node = await StartNodeAsync(new(database, invocations, settings), ct);

        // Act
        var jobId = await node.EnqueueAsync(Probe(ProbeBehaviours.DeferFirstThenThrow, seconds: 1), ct);
        var row = await database.WaitForStatusAsync(new ExpectedJobStatus(jobId, JobStatus.Retrying, RetryPatience), ct);

        // Assert — two runs, one attempt spent: the handler saw attempt 1 both times.
        invocations.CountFor(jobId).Should().Be(2);
        invocations.Runs.Where(run => run.Job.JobId == jobId).Should().OnlyContain(run => run.Job.AttemptCount == 1);
        row.AttemptCount.Should().Be(2);
        (await DeferCountAsync(database, jobId, ct)).Should().Be(1);
    }

    [Fact]
    public async Task Defer_whose_wake_up_cannot_be_stored_writes_nothing_and_is_written_by_its_refire()
    {
        // Arrange — one attempt, so a re-claim of the row would dead-letter it; every try of the defer's write is
        // refused its trigger, so the row write must roll back with it.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var invocations = new ProbeInvocations();
        var failures = TriggerStoreFailures.Rejected(stores: OutcomeWriteRetries.Default.Tries);
        await using var scheduleOnly = await StartScheduleOnlyNodeAsync(database, FastAttempts(1), ct);
        var jobId = await scheduleOnly.EnqueueAsync(Probe(ProbeBehaviours.DeferFirst, seconds: 600), ct);
        var enqueuedAt = DateTime.UtcNow;

        // Act
        await using var worker = await StartNodeFailingTriggerStoresQuicklyAsync(
            new(database, invocations, FastAttempts(1)), failures, ct);
        var deferred = await JobsTestWait.UntilAsync(
            async () => await DeferCountAsync(database, jobId, ct) == 1, RetryPatience, ct);
        var row = await database.ReadJobAsync(jobId, ct);
        var trigger = await database.ReadTriggerAsync(jobId, ct);

        // Assert — no try left a row without its trigger, and the re-fire wrote the defer, not a dead-letter.
        deferred.Should().BeTrue();
        failures.Remaining.Should().Be(0);
        invocations.CountFor(jobId).Should().Be(1);
        row!.Status.Should().Be(JobStatus.Pending);
        row.AttemptCount.Should().Be(1);
        ShouldBeDueAfter(row.NextAttemptAt, enqueuedAt, TenMinutes);
        trigger!.NextFireTime.Should().BeCloseTo(row.NextAttemptAt, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Job_that_defers_to_a_time_past_on_its_last_attempt_is_dead_lettered_not_run_again()
    {
        // Arrange — one attempt; a defer that gave it back would run the job again at once, for ever.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var invocations = new ProbeInvocations();
        await using var node = await StartNodeAsync(new(database, invocations, FastAttempts(1)), ct);

        // Act
        var jobId = await node.EnqueueAsync(Probe(ProbeBehaviours.DeferFirst, seconds: -60), ct);
        var row = await database.WaitForStatusAsync(new ExpectedJobStatus(jobId, JobStatus.DeadLettered, RetryPatience), ct);

        // Assert
        row.AttemptCount.Should().Be(1);
        row.ErrorMessage.Should().Be(BackgroundJobMessages.RetryRequested);
        (await DeferCountAsync(database, jobId, ct)).Should().Be(0);
        invocations.CountFor(jobId).Should().Be(1);
    }

    [Fact]
    public async Task Job_type_with_retry_delays_waits_the_first_delay_after_its_first_failed_attempt()
    {
        // Arrange — a one-second backoff that the delay list replaces.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var settings = FastAttempts(3);
        settings[ProbeKey("RetryDelaysSeconds:0")] = "600";
        settings[ProbeKey("RetryDelaysSeconds:1")] = "1200";
        await using var node = await StartNodeAsync(new(database, new ProbeInvocations(), settings), ct);
        var enqueuedAt = DateTime.UtcNow;

        // Act
        var jobId = await node.EnqueueAsync(Probe(ProbeBehaviours.Throw), ct);
        var row = await database.WaitForStatusAsync(jobId, JobStatus.Retrying, ct);
        var trigger = await database.ReadTriggerAsync(jobId, ct);

        // Assert
        row.AttemptCount.Should().Be(1);
        ShouldBeDueAfter(row.NextAttemptAt, enqueuedAt, TenMinutes);
        trigger!.NextFireTime.Should().BeCloseTo(row.NextAttemptAt, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task Dead_letter_handler_is_called_once_when_the_last_attempt_fails()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var deadLetters = new ProbeDeadLetters();
        await using var node = await JobsTestNode.Create(
            database, FastAttempts(2), services => services.AddProbe(new ProbeInvocations(), deadLetters))
            .StartedAsync(ct);

        // Act
        var jobId = await node.EnqueueAsync(Probe(ProbeBehaviours.Throw), ct);
        await database.WaitForStatusAsync(new ExpectedJobStatus(jobId, JobStatus.DeadLettered, RetryPatience), ct);
        var called = await JobsTestWait.UntilAsync(
            () => Task.FromResult(deadLetters.For(jobId).Count > 0), TimeSpan.FromSeconds(10), ct);
        var calledAgain = await JobsTestWait.UntilAsync(
            () => Task.FromResult(deadLetters.For(jobId).Count > 1), TimeSpan.FromSeconds(3), ct);

        // Assert — once, with the context of the last attempt.
        called.Should().BeTrue();
        calledAgain.Should().BeFalse();
        var job = deadLetters.For(jobId).Should().ContainSingle().Subject;
        job.JobType.Should().Be(ProbePayload.JobType);
        job.TenantId.Should().Be(TenantId);
        job.AttemptCount.Should().Be(2);
    }

    [Fact]
    public async Task Dead_letter_handler_is_called_when_the_node_running_the_last_attempt_is_lost()
    {
        // Arrange — one attempt, run on node A, which dies while running it; node B recovers the firing.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var onA = new ProbeInvocations();
        var deadLettersOnB = new ProbeDeadLetters();
        await using var nodeA = await StartNodeAsync(new(database, onA, OneAttemptOn("node-a")), ct);
        var jobId = await nodeA.EnqueueAsync(Probe(ProbeBehaviours.Block), ct);
        (await JobsTestWait.UntilAsync(() => Task.FromResult(onA.CountFor(jobId) == 1), Patience, ct))
            .Should().BeTrue("node A must be running the last attempt when it dies");
        await using var nodeB = await JobsTestNode.Create(
            database, OneAttemptOn("node-b"), services => services.AddProbe(new ProbeInvocations(), deadLettersOnB))
            .StartedAsync(ct);

        // Act
        await nodeA.KillAsync();
        var row = await database.WaitForStatusAsync(jobId, JobStatus.DeadLettered, ct);
        var called = await JobsTestWait.UntilAsync(
            () => Task.FromResult(deadLettersOnB.For(jobId).Count > 0), TimeSpan.FromSeconds(10), ct);

        // Assert
        row.ErrorMessage.Should().Be(BackgroundJobMessages.StoppedOnLastAttempt);
        called.Should().BeTrue();
        deadLettersOnB.For(jobId).Should().ContainSingle().Which.AttemptCount.Should().Be(1);
    }

    // Due the delay after a moment between the enqueue and now.
    private static void ShouldBeDueAfter(DateTime nextAttemptAt, DateTime enqueuedAt, TimeSpan delay)
    {
        nextAttemptAt.Should().BeOnOrAfter(enqueuedAt + delay - ClockSkew);
        nextAttemptAt.Should().BeOnOrBefore(DateTime.UtcNow + delay + ClockSkew);
    }

    private static BackgroundJobRequest Probe(string behaviour, int seconds) =>
        BackgroundJobRequest.Create(new ProbePayload(behaviour, seconds), TenantId);

    private static Dictionary<string, string?> OneAttemptOn(string instanceId) =>
        new(InstanceId(instanceId)) { [ProbeKey("MaxAttempts")] = "1" };

    private static Task<long> DeferCountAsync(JobsTestDatabase database, long jobId, CancellationToken ct) =>
        database.CountAsync(
            string.Create(
                CultureInfo.InvariantCulture,
                $"""SELECT "DeferCount" FROM jobs."BackgroundJobs" WHERE "Id" = {jobId}"""),
            ct);
}
