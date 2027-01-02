using System.Diagnostics;
using System.Text.Json;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Messaging;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Endatix.Infrastructure.Tests.Features.Outbox;

public sealed class BrokerIntegrationEventPublisherTests
{
    private const string BODY = """{"formId":"12","submissionId":"34","changes":["answers"]}""";
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private readonly FakeMessagePublisher _broker = new();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 29, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task PublishAsync_TwoSubscribers_PublishesTheRowsCloudEventToEachQueue()
    {
        // Arrange
        var publisher = Publisher(Subscriptions(("x.happened", "S1"), ("x.happened", "S2"), ("y.happened", "S3")));
        var row = Row(77, "x.happened", BODY) with { TenantId = 5, OccurredAt = _clock.GetUtcNow().AddMinutes(-1) };

        // Act
        await publisher.PublishAsync(row, TestContext.Current.CancellationToken);

        // Assert
        _broker.Published.Select(published => published.Queue).Should().BeEquivalentTo("S1", "S2");
        var message = _broker.Published.First().Message;
        message.Should().BeEquivalentTo(new
        {
            Id = "77",
            Source = "/endatix/core",
            Type = "x.happened",
            Time = (DateTimeOffset?)row.OccurredAt,
            DataContentType = "application/json",
            DataSchema = "https://docs.endatix.com/schemas/x.happened.v1.yaml",
            DataVersion = (int?)1,
            TenantId = "5",
            TraceParent = (string?)null,
        });
        JsonSerializer.Serialize(message.Data).Should().Be(BODY);
    }

    [Fact]
    public async Task PublishAsync_RowWithTraceId_CarriesTheTraceToTheConsumer()
    {
        // Arrange
        var publisher = Publisher(Subscriptions(("x.happened", "S1")));
        var traceId = ActivityTraceId.CreateRandom().ToHexString();
        var row = Row(78, "x.happened", BODY) with { TraceId = traceId };

        // Act
        await publisher.PublishAsync(row, TestContext.Current.CancellationToken);

        // Assert
        _broker.Published.Single().Message.TraceParent.Should().MatchRegex($"^00-{traceId}-[0-9a-f]{{16}}-01$");
    }

    [Fact]
    public async Task PublishAsync_OneQueueRefuses_StillPublishesToTheOthersAndFailsNamingIt()
    {
        // Arrange
        var publisher = Publisher(Subscriptions(("x.happened", "S1"), ("x.happened", "S2"), ("x.happened", "S3")));
        _broker.Refuse("S1");

        // Act
        var publish = () => publisher.PublishAsync(Row(79, "x.happened", BODY), TestContext.Current.CancellationToken);

        // Assert
        (await publish.Should().ThrowAsync<MessageNotConfirmedException>())
            .Which.Message.Should().Contain("1 of its 3 queues").And.Contain("The queue 'S1' refused event 79.");
        _broker.Published.Select(published => published.Queue).Should().BeEquivalentTo("S2", "S3");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{not json")]
    public async Task PublishAsync_RowWithoutAJsonBody_FailsPermanentlyAndPublishesNothing(string? body)
    {
        // Arrange
        var publisher = Publisher(Subscriptions(("x.happened", "S1")));

        // Act
        var publish = () => publisher.PublishAsync(Row(80, "x.happened", body), TestContext.Current.CancellationToken);

        // Assert
        (await publish.Should().ThrowAsync<OutboxPermanentFailureException>())
            .Which.Message.Should().StartWith("Outbox message 80 (x.happened) has ");
        _broker.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task PublishAsync_NoSubscriber_PublishesNothing()
    {
        // Arrange
        var publisher = Publisher(Subscriptions(("x.happened", "S1")));

        // Act
        await publisher.PublishAsync(Row(81, "y.happened", body: null), TestContext.Current.CancellationToken);

        // Assert
        _broker.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task PublishAsync_LegacyCollectionStatusChangedRow_PublishesToTheSubmissionClosedQueues()
    {
        // Arrange
        var publisher = Publisher(Subscriptions(("submission.closed", "S1")));
        var row = Row(82, "submission.collection_status_changed", BODY) with { Payload = """{"collectionStatus":"screen_out"}""" };

        // Act
        await publisher.PublishAsync(row, TestContext.Current.CancellationToken);

        // Assert
        _broker.Published.Single().Message.Type.Should().Be("submission.closed");
    }

    [Fact]
    public async Task PublishAsync_BrokerCannotPublish_FailsAtOnceWithoutPublishing()
    {
        // Arrange
        var publisher = Publisher(Subscriptions(("x.happened", "S1")));
        _broker.CanPublish = false;

        // Act
        var publish = () => publisher.PublishAsync(Row(83, "x.happened", BODY), TestContext.Current.CancellationToken);

        // Assert
        (await publish.Should().ThrowAsync<MessageNotConfirmedException>())
            .Which.Message.Should().Contain("the broker cannot take a publish now");
        _broker.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task PublishAsync_QueueNeverConfirms_FailsAtHalfTheLeaseAfterPublishingToTheOthers()
    {
        // Arrange
        var publisher = Publisher(Subscriptions(("x.happened", "S1"), ("x.happened", "S2")));
        _broker.NeverConfirm("S1");

        // Act
        var publish = publisher.PublishAsync(Row(84, "x.happened", BODY), TestContext.Current.CancellationToken);
        await _broker.SilentPublishStarted.Task;
        _clock.Advance((_lease / 2) - TimeSpan.FromSeconds(1));
        var pendingBeforeTheLimit = !publish.IsCompleted;
        _clock.Advance(TimeSpan.FromSeconds(1));
        var failure = await Record.ExceptionAsync(() => publish);

        // Assert
        pendingBeforeTheLimit.Should().BeTrue();
        failure.Should().BeOfType<MessageNotConfirmedException>()
            .Which.Message.Should().Contain("the queue 'S1' did not confirm in time");
        _broker.Published.Select(published => published.Queue).Should().Equal("S2");
    }

    [Fact]
    public async Task PublishAsync_BatchSpentHalfTheLease_FailsTheNextRowAtOnce()
    {
        // Arrange
        var publisher = Publisher(Subscriptions(("x.happened", "S1"), ("y.happened", "S2")));
        _broker.NeverConfirm("S1");
        var first = publisher.PublishAsync(Row(85, "x.happened", BODY), TestContext.Current.CancellationToken);
        await _broker.SilentPublishStarted.Task;
        _clock.Advance(_lease / 2);
        await Record.ExceptionAsync(() => first);

        // Act
        var next = () => publisher.PublishAsync(Row(86, "y.happened", BODY), TestContext.Current.CancellationToken);

        // Assert
        (await next.Should().ThrowAsync<MessageNotConfirmedException>())
            .Which.Message.Should().Contain("its batch used up");
        _broker.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task PublishAsync_RelayStops_LetsTheCancellationThrough()
    {
        // Arrange
        var publisher = Publisher(Subscriptions(("x.happened", "S1")));
        _broker.NeverConfirm("S1");
        using var stopping = new CancellationTokenSource();

        // Act
        var publish = publisher.PublishAsync(Row(87, "x.happened", BODY), stopping.Token);
        await _broker.SilentPublishStarted.Task;
        await stopping.CancelAsync();
        var failure = await Record.ExceptionAsync(() => publish);

        // Assert
        failure.Should().BeAssignableTo<OperationCanceledException>();
    }

    private BrokerIntegrationEventPublisher Publisher(OutboxSubscriptions subscriptions) => new(
        _broker,
        new OutboxSubscriberQueues(subscriptions),
        Options.Create(new OutboxOptions { LeaseSeconds = (int)_lease.TotalSeconds }),
        _clock,
        NullLogger<BrokerIntegrationEventPublisher>.Instance);

    internal static OutboxSubscriptions Subscriptions(params (string EventType, string JobType)[] subscriptions) =>
        new(subscriptions.Select(subscription => new OutboxJobSubscription { EventType = subscription.EventType, JobType = subscription.JobType }));

    private static BrokerRow Row(long id, string eventType, string? body) => new(id, eventType, body);

    private sealed record BrokerRow(long Id, string EventType, string? MessageBody) : IOutboxMessage
    {
        public string Payload { get; init; } = "{}";
        public long TenantId { get; init; } = 5;
        public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UnixEpoch;
        public int SchemaVersion => 1;
        public int Attempts => 0;
        public string? TraceId { get; init; }
    }
}
