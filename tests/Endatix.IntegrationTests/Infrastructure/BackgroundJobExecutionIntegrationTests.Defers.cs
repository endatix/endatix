using System.Globalization;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.Modules.Jobs.Runtime;

namespace Endatix.IntegrationTests;

/// <summary>
/// A handler that defers its job, on a real scheduler store: the row waits as <c>Pending</c> for the handler's time
/// with its attempt given back, and the wake-up moves with it.
/// </summary>
public sealed partial class BackgroundJobExecutionIntegrationTests
{
    [Fact]
    public async Task Job_whose_handler_defers_waits_until_then_with_its_attempt_given_back()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        await using var node = await StartNodeAsync(new(database, new ProbeInvocations(), FastAttempts(3)), ct);
        var enqueuedAt = DateTime.UtcNow;

        // Act
        var jobId = await node.EnqueueAsync(Probe(ProbeBehaviours.DEFER_FIRST, seconds: 600), ct);
        var deferred = await JobsTestWait.UntilAsync(async () => await DeferCountAsync(database, jobId, ct) == 1, Patience, ct);
        var row = await database.ReadJobAsync(jobId, ct);

        // Assert — the row waits as Pending for the handler's time, its trigger with it, and keeps no error.
        deferred.Should().BeTrue();
        row!.Status.Should().Be(JobStatus.Pending);
        row.AttemptCount.Should().Be(1);
        row.ErrorMessage.Should().BeNull();
        await ShouldBeDueAfterAsync(database, row, enqueuedAt);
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

        // Act — 6 s, past the 5 s a defer must be ahead to give its attempt back, so the second run comes 6 s later.
        var jobId = await node.EnqueueAsync(Probe(ProbeBehaviours.DEFER_FIRST_THEN_THROW, seconds: 6), ct);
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
        var jobId = await scheduleOnly.EnqueueAsync(Probe(ProbeBehaviours.DEFER_FIRST, seconds: 600), ct);
        var enqueuedAt = DateTime.UtcNow;

        // Act
        await using var worker = await StartNodeFailingTriggerStoresQuicklyAsync(
            new(database, invocations, FastAttempts(1)), failures, ct);
        var deferred = await JobsTestWait.UntilAsync(
            async () => await DeferCountAsync(database, jobId, ct) == 1, RetryPatience, ct);
        var row = await database.ReadJobAsync(jobId, ct);

        // Assert — no try left a row without its trigger, and the re-fire wrote the defer, not a dead-letter.
        deferred.Should().BeTrue();
        failures.Remaining.Should().Be(0);
        invocations.CountFor(jobId).Should().Be(1);
        row!.Status.Should().Be(JobStatus.Pending);
        row.AttemptCount.Should().Be(1);
        await ShouldBeDueAfterAsync(database, row, enqueuedAt);
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(1)]
    public async Task Job_that_defers_to_a_time_past_or_sooner_than_5_seconds_on_its_last_attempt_is_dead_lettered_not_run_again(
        int seconds)
    {
        // Arrange — one attempt; a defer that gave it back would run the job again and again.
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);
        var invocations = new ProbeInvocations();
        await using var node = await StartNodeAsync(new(database, invocations, FastAttempts(1)), ct);

        // Act
        var jobId = await node.EnqueueAsync(Probe(ProbeBehaviours.DEFER_FIRST, seconds: seconds), ct);
        var row = await database.WaitForStatusAsync(new ExpectedJobStatus(jobId, JobStatus.DeadLettered, RetryPatience), ct);

        // Assert
        row.AttemptCount.Should().Be(1);
        row.ErrorMessage.Should().Be(BackgroundJobMessages.RETRY_REQUESTED_ON_LAST_ATTEMPT);
        (await DeferCountAsync(database, jobId, ct)).Should().Be(0);
        invocations.CountFor(jobId).Should().Be(1);
    }

    [Fact]
    public async Task Defer_count_column_has_a_default_so_a_node_of_an_earlier_version_can_still_insert_jobs()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await JobsTestDatabase.CreateAsync(fixture, ct);

        // Act — a node migrates the database as it starts.
        await using var node = await StartNodeAsync(new(database, new ProbeInvocations(), FastAttempts(1)), ct);
        var columns = await database.CountAsync(
            """
            SELECT count(*) FROM INFORMATION_SCHEMA.COLUMNS
            WHERE TABLE_SCHEMA = 'jobs' AND TABLE_NAME = 'BackgroundJobs' AND COLUMN_NAME = 'DeferCount'
                AND IS_NULLABLE = 'NO' AND COLUMN_DEFAULT IS NOT NULL
            """,
            ct);

        // Assert
        columns.Should().Be(1);
    }

    private static Task<long> DeferCountAsync(JobsTestDatabase database, long jobId, CancellationToken ct) =>
        database.CountAsync(
            string.Create(
                CultureInfo.InvariantCulture,
                $"""SELECT "DeferCount" FROM jobs."BackgroundJobs" WHERE "Id" = {jobId}"""),
            ct);
}
