using System.Data.Common;
using Endatix.Modules.Jobs.Runtime;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Time.Testing;
using Quartz;

namespace Endatix.Modules.Jobs.Tests.Runtime;

public class QuartzJobWakeupTests
{
    private const long JOB_ID = 42;
    private const string JOB_TYPE = "TenantProbe";

    [Fact]
    public async Task RescheduleAndCommitAsync_LaterTime_MovesTheJobsOwnTriggerToItAsAnOrdinaryFiringThenCommits()
    {
        // Arrange
        var at = DateTimeOffset.UtcNow.AddMinutes(10);

        // Act
        var (moved, transaction) = await MovedTriggerAsync(at);

        // Assert — the job's one trigger key, due at the row's time, with no take-over mark and no scheduler retry.
        moved.Key.Should().Be(new TriggerKey(JOB_ID.ToString(System.Globalization.CultureInfo.InvariantCulture), JOB_TYPE));
        moved.StartTimeUtc.Should().Be(at);
        moved.JobDataMap.ContainsKey(BackgroundJobExecution.ReclaimKey).Should().BeFalse();
        moved.RetryPolicy.Should().BeNull();
        await transaction.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(-3600)]
    [InlineData(0)]
    [InlineData(4)]
    public async Task RescheduleAndCommitAsync_TimeUnderFiveSecondsFromTheSchedulersNow_MovesTheTriggerFiveSecondsAhead(
        int secondsFromNow)
    {
        // Arrange — the scheduler's clock, which a slow write or a lagging application clock can leave ahead of the time.
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var (wakeup, scheduler, transaction) = Build(new FakeTimeProvider(now));
        ITrigger? moved = null;
        scheduler.RescheduleJob(Arg.Any<TriggerKey>(), Arg.Do<ITrigger>(trigger => moved = trigger), Arg.Any<CancellationToken>())
            .Returns(now);

        // Act
        await wakeup.RescheduleAndCommitAsync(
            transaction, new JobWakeup(JOB_ID, JOB_TYPE, now.AddSeconds(secondsFromNow)), TestContext.Current.CancellationToken);

        // Assert — not at once: the trigger is still firing, and a second firing before this one completes would be
        // deleted by its completion.
        moved!.StartTimeUtc.Should().Be(now.AddSeconds(5));
    }

    [Fact]
    public async Task RescheduleAndCommitAsync_DurableJobGoneWithItsTrigger_StoresTheJobAgainAndTheTrigger()
    {
        // Arrange — the job's durable job, and with it its trigger, were deleted while the attempt ran.
        var (wakeup, scheduler, transaction) = Build();
        scheduler.RescheduleJob(Arg.Any<TriggerKey>(), Arg.Any<ITrigger>(), Arg.Any<CancellationToken>())
            .Returns((DateTimeOffset?)null);
        var tries = 0;
        scheduler.ScheduleJob(Arg.Any<ITrigger>(), ScheduleJobOptions.Replacing, Arg.Any<CancellationToken>())
            .Returns(_ => ++tries == 1
                ? throw new JobPersistenceException("The job referenced by the trigger does not exist.")
                : new ValueTask<DateTimeOffset>(DateTimeOffset.UtcNow));
        scheduler.Exists(Arg.Any<JobKey>(), Arg.Any<CancellationToken>()).Returns(false);

        // Act
        await wakeup.RescheduleAndCommitAsync(
            transaction, new JobWakeup(JOB_ID, JOB_TYPE, DateTimeOffset.UtcNow.AddMinutes(1)), TestContext.Current.CancellationToken);

        // Assert
        await scheduler.Received(1).AddJob(
            Arg.Is<IJobDetail>(job => job.Key.Name == JOB_TYPE), AddJobOptions.Replacing, Arg.Any<CancellationToken>());
        tries.Should().Be(2);
        await transaction.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RescheduleAndCommitAsync_TriggerGone_StoresItAsANewOne()
    {
        // Arrange — the trigger was deleted with its job, so there is nothing to reschedule.
        var (wakeup, scheduler, transaction) = Build();
        scheduler.RescheduleJob(Arg.Any<TriggerKey>(), Arg.Any<ITrigger>(), Arg.Any<CancellationToken>())
            .Returns((DateTimeOffset?)null);

        // Act
        await wakeup.RescheduleAndCommitAsync(
            transaction, new JobWakeup(JOB_ID, JOB_TYPE, DateTimeOffset.UtcNow.AddMinutes(1)), TestContext.Current.CancellationToken);

        // Assert
        await scheduler.Received(1).ScheduleJob(Arg.Any<ITrigger>(), ScheduleJobOptions.Replacing, Arg.Any<CancellationToken>());
        await transaction.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ScheduleAndCommitAsync_NewJobs_StoresOneTriggerEachAtItsTimeOrNowThenCommits()
    {
        // Arrange — the durable job of the type is already in the store.
        var (wakeup, scheduler, transaction) = Build();
        scheduler.Exists(Arg.Any<JobKey>(), Arg.Any<CancellationToken>()).Returns(true);
        var stored = new List<ITrigger>();
        scheduler.ScheduleJob(Arg.Do<ITrigger>(stored.Add), Arg.Any<ScheduleJobOptions>(), Arg.Any<CancellationToken>())
            .Returns(DateTimeOffset.UtcNow);
        var later = DateTimeOffset.UtcNow.AddHours(1);

        // Act
        await wakeup.ScheduleAndCommitAsync(
            transaction,
            [new JobWakeup(1, JOB_TYPE), new JobWakeup(2, JOB_TYPE, later)],
            TestContext.Current.CancellationToken);

        // Assert
        stored.Select(trigger => trigger.Key.Name).Should().Equal("1", "2");
        stored[0].StartTimeUtc.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
        stored[1].StartTimeUtc.Should().Be(later);
        await transaction.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PrepareAsync_BeforeAnyWakeup_BuildsTheScheduler()
    {
        // Arrange
        var factory = Substitute.For<ISchedulerFactory>();
        var wakeup = new QuartzJobWakeup(factory, new StoredDurableJobs());

        // Act
        await wakeup.PrepareAsync(TestContext.Current.CancellationToken);

        // Assert
        await factory.Received(1).GetScheduler(Arg.Any<CancellationToken>());
    }

    // The trigger the wake-up moves the job's own one to, for a job due at, and the transaction it commits.
    private static async Task<(ITrigger Moved, IDbContextTransaction Transaction)> MovedTriggerAsync(DateTimeOffset at)
    {
        var (wakeup, scheduler, transaction) = Build();
        ITrigger? moved = null;
        scheduler.RescheduleJob(Arg.Any<TriggerKey>(), Arg.Do<ITrigger>(trigger => moved = trigger), Arg.Any<CancellationToken>())
            .Returns(at);
        await wakeup.RescheduleAndCommitAsync(transaction, new JobWakeup(JOB_ID, JOB_TYPE, at), TestContext.Current.CancellationToken);
        return (moved!, transaction);
    }

    private static (QuartzJobWakeup Wakeup, IScheduler Scheduler, IDbContextTransaction Transaction) Build(
        TimeProvider? clock = null)
    {
        var scheduler = Substitute.For<IScheduler>();
        scheduler.TimeProvider.Returns(clock ?? TimeProvider.System);
        var factory = Substitute.For<ISchedulerFactory>();
        factory.GetScheduler(Arg.Any<CancellationToken>()).Returns(scheduler);
        // The relational transaction the scheduler enlists in is read through IInfrastructure, as EF Core exposes it.
        var transaction = Substitute.For<IDbContextTransaction, IInfrastructure<DbTransaction>>();
        ((IInfrastructure<DbTransaction>)transaction).Instance.Returns(new OpenTransaction(Substitute.For<DbConnection>()));
        return (new QuartzJobWakeup(factory, new StoredDurableJobs()), scheduler, transaction);
    }

    // A transaction still on its connection, which is all the scheduler checks before it enlists.
    private sealed class OpenTransaction(DbConnection connection) : DbTransaction
    {
        public override System.Data.IsolationLevel IsolationLevel => System.Data.IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection => connection;

        public override void Commit()
        {
        }

        public override void Rollback()
        {
        }
    }
}
