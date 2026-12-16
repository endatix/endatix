using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// A subscriber that throws <see cref="OutboxPermanentFailureException"/>: its job fails on its first attempt, and the
/// outbox row is still sent. Each test runs a web host on a database of its own.
/// </summary>
[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class OutboxPermanentFailureTests(DbIntegrationFixture fixture)
{
    private const int SENT = 1;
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

    internal sealed class PermanentlyFailingWork : IOutboxWork<PermanentlyFailingWork>
    {
        public static string JobType => "TestPermanentlyFailingWork";

        public static IReadOnlyCollection<string> HandledEventTypes { get; } = [EVENT_TYPE];

        public OutboxWork Read(IOutboxMessage message) =>
            OutboxWork.For(_ => throw new OutboxPermanentFailureException("Retired event type."));
    }
}
