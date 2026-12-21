using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.Modules.Jobs.Runtime;

namespace Endatix.IntegrationTests;

/// <summary>
/// The outcomes a handler can return, and the times a job can be given, through <see cref="IBackgroundJobQueue"/> on a
/// real scheduler store: a run-at time, and a retry at a time the handler names.
/// </summary>
public sealed partial class BackgroundJobExecutionIntegrationTests
{
    // The handler asks for its time when it runs, somewhere between the enqueue and the moment the test reads the row,
    // so the row's time is checked against that window, widened by a second for clocks that disagree.
    private static readonly TimeSpan _clockSkew = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan _tenMinutes = TimeSpan.FromMinutes(10);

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
        var jobId = await node.EnqueueAsync(Probe(ProbeBehaviours.RETRY_IN, seconds: 600), ct);
        var row = await database.WaitForStatusAsync(jobId, JobStatus.Retrying, ct);

        // Assert — the attempt counts, and the row and its trigger say the handler's time.
        row.AttemptCount.Should().Be(1);
        row.ErrorMessage.Should().Be(BackgroundJobMessages.RETRY_REQUESTED);
        await ShouldBeDueAfterAsync(database, row, enqueuedAt);
    }

    [Fact]
    public async Task Job_whose_handler_asks_for_a_retry_now_waits_five_seconds_and_is_dead_lettered_on_its_last_attempt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var invocations = new ProbeInvocations();
        await using var node = await StartNodeAsync(new(database, invocations, FastAttempts(2)), ct);

        // Act
        var jobId = await node.EnqueueAsync(Probe(ProbeBehaviours.RETRY_IN, seconds: 0), ct);
        var row = await database.WaitForStatusAsync(new ExpectedJobStatus(jobId, JobStatus.DeadLettered, RetryPatience), ct);

        // Assert
        row.AttemptCount.Should().Be(2);
        row.ErrorMessage.Should().Be(BackgroundJobMessages.RETRY_REQUESTED_ON_LAST_ATTEMPT);
        var starts = invocations.Runs.Where(run => run.Job.JobId == jobId).Select(run => run.StartedAt).Order().ToList();
        starts.Should().HaveCount(2);
        (starts[1] - starts[0]).Should().BeGreaterThanOrEqualTo(BackgroundJobRetryPolicy.SoonestRetry - _clockSkew);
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

        // Assert
        row.AttemptCount.Should().Be(1);
        await ShouldBeDueAfterAsync(database, row, enqueuedAt);
    }

    // Due ten minutes after a moment between the enqueue and now, and its trigger fires when the row says.
    private static async Task ShouldBeDueAfterAsync(JobsTestDatabase database, JobRow row, DateTime enqueuedAt)
    {
        row.NextAttemptAt.Should().BeOnOrAfter(enqueuedAt + _tenMinutes - _clockSkew);
        row.NextAttemptAt.Should().BeOnOrBefore(DateTime.UtcNow + _tenMinutes + _clockSkew);
        (await database.ReadTriggerAsync(row.Id, TestContext.Current.CancellationToken))!.NextFireTime
            .Should().BeCloseTo(row.NextAttemptAt, TimeSpan.FromMilliseconds(1));
    }

    private static BackgroundJobRequest Probe(string behaviour, int seconds) =>
        BackgroundJobRequest.Create(new ProbePayload(behaviour, seconds), TenantId);
}
