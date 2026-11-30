using Endatix.Modules.Jobs.Runtime;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Quartz;

namespace Endatix.Modules.Jobs.Tests.Runtime;

public class QuartzJobWakeupTests
{
    private const long JobId = 42;
    private const string JobType = "TenantProbe";

    [Fact]
    public async Task RescheduleAndCommitAsync_LaterTime_MovesTheJobsOwnTriggerToItAsAnOrdinaryFiringThenCommits()
    {
        // Arrange
        var (wakeup, scheduler, transaction) = Build();
        var at = DateTimeOffset.UtcNow.AddMinutes(10);
        ITrigger? moved = null;
        scheduler.RescheduleJob(Arg.Any<TriggerKey>(), Arg.Do<ITrigger>(trigger => moved = trigger), Arg.Any<CancellationToken>())
            .Returns(at);

        // Act
        await wakeup.RescheduleAndCommitAsync(
            transaction, new JobWakeup(JobId, JobType, at), TestContext.Current.CancellationToken);

        // Assert — the job's one trigger key, due at the row's time, with no take-over mark and no scheduler retry.
        moved!.Key.Should().Be(new TriggerKey(JobId.ToString(System.Globalization.CultureInfo.InvariantCulture), JobType));
        moved.StartTimeUtc.Should().Be(at);
        moved.JobDataMap.ContainsKey(BackgroundJobExecution.ReclaimKey).Should().BeFalse();
        moved.RetryPolicy.Should().BeNull();
        await transaction.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RescheduleAndCommitAsync_TimeAlreadyPast_FiresNowRatherThanAsAMisfire()
    {
        // Arrange
        var (wakeup, scheduler, transaction) = Build();
        ITrigger? moved = null;
        scheduler.RescheduleJob(Arg.Any<TriggerKey>(), Arg.Do<ITrigger>(trigger => moved = trigger), Arg.Any<CancellationToken>())
            .Returns(DateTimeOffset.UtcNow);

        // Act
        await wakeup.RescheduleAndCommitAsync(
            transaction, new JobWakeup(JobId, JobType, DateTimeOffset.UtcNow.AddHours(-1)), TestContext.Current.CancellationToken);

        // Assert
        moved!.StartTimeUtc.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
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
            transaction, new JobWakeup(JobId, JobType, DateTimeOffset.UtcNow.AddMinutes(1)), TestContext.Current.CancellationToken);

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
            [new JobWakeup(1, JobType), new JobWakeup(2, JobType, later)],
            TestContext.Current.CancellationToken);

        // Assert
        stored.Select(trigger => trigger.Key.Name).Should().Equal("1", "2");
        stored[0].StartTimeUtc.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
        stored[1].StartTimeUtc.Should().Be(later);
        await transaction.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PrepareAsync_BuildsTheScheduler()
    {
        // Arrange
        var factory = Substitute.For<ISchedulerFactory>();
        var wakeup = new QuartzJobWakeup(factory, new StoredDurableJobs());

        // Act
        await wakeup.PrepareAsync(TestContext.Current.CancellationToken);

        // Assert
        await factory.Received(1).GetScheduler(Arg.Any<CancellationToken>());
    }

    private static (QuartzJobWakeup Wakeup, IScheduler Scheduler, IDbContextTransaction Transaction) Build()
    {
        var scheduler = Substitute.For<IScheduler>();
        scheduler.TimeProvider.Returns(TimeProvider.System);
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
