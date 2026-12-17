using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// A subscriber that throws <see cref="OutboxPermanentFailureException"/>: its job fails on its first attempt, and the
/// outbox row is still sent, unless the throw comes while the relay enqueues, which fails the row. Each test runs a web
/// host on a database of its own.
/// </summary>
[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class OutboxPermanentFailureTests(DbIntegrationFixture fixture)
{
    private const int SENT = 1;
    private const int FAILED = 2;
    private const string EVENT_TYPE = "probe.happened";

    [Fact]
    public async Task Job_permanent_failure_fails_the_job_on_its_first_attempt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = await FanOutHost.StartAsync(
            fixture,
            new FanOutHostSetup(services => services.AddOutboxWork<PermanentlyFailingWork>()),
            ct);

        // Act
        await host.InsertMessageAsync(new OutboxRow(403, EVENT_TYPE, TenantId: 5), ct);
        var delivery = await Record.ExceptionAsync(() => host.DeliverOutboxAsync(ct));

        // Assert — the delivery sent the row; only the job failed.
        delivery.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain(PermanentlyFailingWork.JobType);
        (await host.Database.CountAsync(
            $"""SELECT count(*) FROM jobs."BackgroundJobs" WHERE "JobType" = '{PermanentlyFailingWork.JobType}' AND "Status" = {(int)JobStatus.Failed}""",
            ct)).Should().Be(1);
        (await host.ReadMessageAsync(403, ct)).Status.Should().Be(SENT);
        var attempts = await host.Database.QueryAsync(
            $"""SELECT "AttemptCount" FROM jobs."BackgroundJobs" WHERE "JobType" = '{PermanentlyFailingWork.JobType}'""",
            reader => reader.GetInt32(0),
            ct);
        attempts.Should().Equal(1);
    }

    [Fact]
    public async Task Permanent_failure_while_the_relay_enqueues_fails_the_row_on_its_first_attempt()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = await FanOutHost.StartAsync(
            fixture,
            new FanOutHostSetup(services => services.AddOutboxWork<PermanentlyFailingWork>(
                appLevelTenant: _ => throw new OutboxPermanentFailureException("Payload names no tenant.")))
            {
                RunsBackgroundWork = true,
            },
            ct);

        // Act
        await host.InsertMessageAsync(new OutboxRow(404, EVENT_TYPE, OutboxAppLevel.NoTenant), ct);
        var failed = await host.WaitForMessageAsync(404, message => message.Status == FAILED, ct);

        // Assert
        failed.Should().BeTrue();
        (await host.Database.QueryAsync(
            """SELECT "Status", "Attempts", "NextAttemptAt" FROM "OutboxMessages" WHERE "Id" = 404""",
            reader => (reader.GetInt32(0), reader.GetInt32(1), !reader.IsDBNull(2)),
            ct)).Should().Equal((FAILED, 1, false));
        (await host.Database.CountAsync("""SELECT count(*) FROM jobs."BackgroundJobs" """, ct)).Should().Be(0);
    }

    internal sealed class PermanentlyFailingWork : IOutboxWork<PermanentlyFailingWork>
    {
        public static string JobType => "TestPermanentlyFailingWork";

        public static IReadOnlyCollection<string> HandledEventTypes { get; } = [EVENT_TYPE];

        public OutboxWork Read(IOutboxMessage message) =>
            OutboxWork.For(_ => throw new OutboxPermanentFailureException("Retired event type."));
    }
}
