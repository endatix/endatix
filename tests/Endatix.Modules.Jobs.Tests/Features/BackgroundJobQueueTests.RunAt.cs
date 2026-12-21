using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Endatix.Modules.Jobs.Tests.Features;

/// <summary>When an enqueued job is first due, and the wake-up it is given for that time.</summary>
public partial class BackgroundJobQueueTests
{
    private List<JobWakeup> CapturedWakeups()
    {
        List<JobWakeup> wakeups = [];
        _wakeup.ScheduleAndCommitAsync(
            Arg.Any<IDbContextTransaction>(),
            Arg.Do<IReadOnlyList<JobWakeup>>(wakeups.AddRange),
            Arg.Any<CancellationToken>());
        return wakeups;
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(-24, false)]
    public async Task EnqueueAsync_RunAt_PersistsTheJobDueThenOrNowWhenPastAndWakesItSo(int hoursFromNow, bool later)
    {
        // Arrange — "now" is the scheduler's own clock, so a wake-up due now names no time.
        var runAt = new DateTimeOffset(Now).AddHours(hoursFromNow);
        var wakeups = CapturedWakeups();

        // Act
        await _queue.EnqueueAsync(Request() with { RunAt = runAt }, TestContext.Current.CancellationToken);

        // Assert
        var job = await _dbContext.BackgroundJobs.SingleAsync(TestContext.Current.CancellationToken);
        job.NextAttemptAt.Should().Be(later ? runAt.UtcDateTime : Now);
        wakeups.Should().ContainSingle().Which.At.Should().Be(later ? runAt : null);
    }

    [Fact]
    public async Task EnqueueManyAsync_MixedRunAtTimes_PersistsAndWakesEachJobAtItsOwnTime()
    {
        // Arrange
        var later = new DateTimeOffset(Now).AddHours(1);
        var wakeups = CapturedWakeups();
        var requests = new[] { Request() with { RunAt = later }, Request(), Request() with { RunAt = later.AddDays(-1) } };

        // Act
        var jobIds = await _queue.EnqueueManyAsync(requests, TestContext.Current.CancellationToken);

        // Assert
        var jobs = await _dbContext.BackgroundJobs.OrderBy(job => job.Id).ToListAsync(TestContext.Current.CancellationToken);
        jobs.Select(job => job.NextAttemptAt).Should().Equal(later.UtcDateTime, Now, Now);
        wakeups.Select(wakeup => (wakeup.JobId, wakeup.At)).Should().Equal(
            (jobIds[0], (DateTimeOffset?)later), (jobIds[1], null), (jobIds[2], null));
    }

    [Fact]
    public async Task EnqueueAsync_DedupKeyOfAJobThatExists_LeavesThatJobsTimeAsItIs()
    {
        // Arrange
        var keyed = Request() with { DedupKey = "42:A", RunAt = new DateTimeOffset(Now).AddHours(1) };
        var existingId = await _queue.EnqueueAsync(keyed, TestContext.Current.CancellationToken);
        _wakeup.ClearReceivedCalls();

        // Act
        var jobId = await _queue.EnqueueAsync(keyed with { RunAt = keyed.RunAt!.Value.AddHours(2) }, TestContext.Current.CancellationToken);

        // Assert
        jobId.Should().Be(existingId);
        (await _dbContext.BackgroundJobs.SingleAsync(TestContext.Current.CancellationToken))
            .NextAttemptAt.Should().Be(keyed.RunAt.Value.UtcDateTime);
        _wakeup.ReceivedCalls().Should().BeEmpty();
    }
}
