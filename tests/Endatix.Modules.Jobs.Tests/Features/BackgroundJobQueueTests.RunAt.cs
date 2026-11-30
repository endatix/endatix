using System.Diagnostics;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Modules.Jobs.Features;
using Endatix.Modules.Jobs.Persistence;
using Endatix.Modules.Jobs.Runtime;
using Endatix.Modules.Jobs.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute.ExceptionExtensions;

namespace Endatix.Modules.Jobs.Tests.Features;

/// <summary>Enqueueing a job that is to run later.</summary>
public partial class BackgroundJobQueueTests
{
    [Fact]
    public async Task EnqueueAsync_RunAtLater_PersistsTheJobDueThenAndWakesItThen()
    {
        // Arrange
        var runAt = new DateTimeOffset(Now).AddHours(3);
        IReadOnlyList<JobWakeup>? wakeups = null;
        await _wakeup.ScheduleAndCommitAsync(
            Arg.Any<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction>(),
            Arg.Do<IReadOnlyList<JobWakeup>>(scheduled => wakeups = scheduled),
            Arg.Any<CancellationToken>());

        // Act
        await _queue.EnqueueAsync(Request() with { RunAt = runAt }, TestContext.Current.CancellationToken);

        // Assert
        var job = await _dbContext.BackgroundJobs.SingleAsync(TestContext.Current.CancellationToken);
        job.NextAttemptAt.Should().Be(runAt.UtcDateTime);
        wakeups.Should().ContainSingle().Which.At.Should().Be(runAt);
    }

    [Fact]
    public async Task EnqueueAsync_RunAtAlreadyPast_PersistsTheJobDueNowAndWakesItNow()
    {
        // Arrange
        IReadOnlyList<JobWakeup>? wakeups = null;
        await _wakeup.ScheduleAndCommitAsync(
            Arg.Any<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction>(),
            Arg.Do<IReadOnlyList<JobWakeup>>(scheduled => wakeups = scheduled),
            Arg.Any<CancellationToken>());

        // Act
        await _queue.EnqueueAsync(
            Request() with { RunAt = new DateTimeOffset(Now).AddDays(-1) }, TestContext.Current.CancellationToken);

        // Assert — "now" is the scheduler's own clock, so the wake-up names no time.
        var job = await _dbContext.BackgroundJobs.SingleAsync(TestContext.Current.CancellationToken);
        job.NextAttemptAt.Should().Be(Now);
        wakeups.Should().ContainSingle().Which.At.Should().BeNull();
    }
}
