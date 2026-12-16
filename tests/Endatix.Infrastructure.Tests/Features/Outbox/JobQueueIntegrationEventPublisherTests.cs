using System.Diagnostics.Metrics;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Endatix.Infrastructure.Tests.Features.Outbox;

public sealed class JobQueueIntegrationEventPublisherTests
{
    [Fact]
    public async Task PublishAsync_MultipleSubscribers_CallsEnqueueManyOnce()
    {
        // Arrange
        var queue = Substitute.For<IBackgroundJobQueue>();
        IReadOnlyList<BackgroundJobRequest>? enqueued = null;
        queue.EnqueueManyAsync(Arg.Do<IReadOnlyList<BackgroundJobRequest>>(requests => enqueued = requests), Arg.Any<CancellationToken>())
            .Returns([1L, 2L]);
        await using var provider = Services(queue, services =>
        {
            services.AddOutboxJobSubscription("x.happened", message => new FirstPayload(message.Id));
            services.AddOutboxJobSubscription("x.happened", message => new SecondPayload(message.Id));
        });
        var publisher = provider.GetRequiredService<JobQueueIntegrationEventPublisher>();
        var message = new OutboxMessageStub(77, "x.happened", "{}", 5);

        // Act
        await publisher.PublishAsync(message, TestContext.Current.CancellationToken);

        // Assert
        await queue.Received(1).EnqueueManyAsync(Arg.Any<IReadOnlyList<BackgroundJobRequest>>(), Arg.Any<CancellationToken>());
        enqueued.Should().NotBeNull();
        enqueued.Select(request => (request.JobType, request.Scope.TenantId, request.DedupKey, request.CreatedByUserId))
            .Should().Equal(("S1", 5L, "77:S1", (long?)null), ("S2", 5L, "77:S2", (long?)null));
    }

    [Fact]
    public async Task PublishAsync_NoSubscriber_EnqueuesNothing()
    {
        // Arrange
        var queue = Substitute.For<IBackgroundJobQueue>();
        await using var provider = Services(queue, services =>
            services.AddOutboxJobSubscription("x.happened", message => new FirstPayload(message.Id)));
        var publisher = provider.GetRequiredService<JobQueueIntegrationEventPublisher>();

        // Act
        await publisher.PublishAsync(new OutboxMessageStub(78, "y.happened", "{}", 5), TestContext.Current.CancellationToken);

        // Assert
        queue.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("y.happened", Microsoft.Extensions.Logging.LogLevel.Information)]
    [InlineData("submission.lapsed", Microsoft.Extensions.Logging.LogLevel.Debug)]
    public async Task PublishAsync_NoSubscriber_LogsAnUnknownTypeAboveARoutineLifecycleOne(
        string eventType,
        Microsoft.Extensions.Logging.LogLevel expected)
    {
        // Arrange
        var queue = Substitute.For<IBackgroundJobQueue>();
        await using var provider = Services(queue, services =>
            services.AddOutboxJobSubscription("x.happened", message => new FirstPayload(message.Id)));
        var logger = Substitute.For<Microsoft.Extensions.Logging.ILogger<JobQueueIntegrationEventPublisher>>();
        logger.IsEnabled(Arg.Any<Microsoft.Extensions.Logging.LogLevel>()).Returns(true);
        var publisher = new JobQueueIntegrationEventPublisher(
            provider,
            provider.GetRequiredService<OutboxSubscriptions>(),
            provider.GetRequiredService<IMeterFactory>(),
            logger);

        // Act
        await publisher.PublishAsync(new OutboxMessageStub(79, eventType, "{}", 5), TestContext.Current.CancellationToken);

        // Assert
        logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(Microsoft.Extensions.Logging.ILogger.Log))
            .Select(call => call.GetArguments()[0])
            .Should().Equal(expected);
    }

    [Fact]
    public async Task PublishAsync_LegacyCollectionStatusChangedRow_EnqueuesTheSubmissionClosedSubscriptions()
    {
        // Arrange
        var queue = Substitute.For<IBackgroundJobQueue>();
        await using var provider = Services(queue, services =>
            services.AddOutboxJobSubscription("submission.closed", message => new FirstPayload(message.Id)));
        var publisher = provider.GetRequiredService<JobQueueIntegrationEventPublisher>();

        // Act
        await publisher.PublishAsync(
            new OutboxMessageStub(79, "submission.collection_status_changed", """{"collectionStatus":"screen_out"}""", 5),
            TestContext.Current.CancellationToken);

        // Assert
        await queue.Received(1).EnqueueManyAsync(
            Arg.Is<IReadOnlyList<BackgroundJobRequest>>(requests => requests.Count == 1),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PublishAsync_AppLevelMessageWithoutResolver_ThrowsAndEnqueuesNothing()
    {
        // Arrange
        var queue = Substitute.For<IBackgroundJobQueue>();
        await using var provider = Services(queue, services =>
            services.AddOutboxJobSubscription("x.happened", message => new FirstPayload(message.Id)));
        var publisher = provider.GetRequiredService<JobQueueIntegrationEventPublisher>();

        // Act
        var publish = () => publisher.PublishAsync(
            new OutboxMessageStub(79, "x.happened", "{}", 0), TestContext.Current.CancellationToken);

        // Assert
        (await publish.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Be("Outbox message 79 (x.happened) resolved no tenant for subscriber S1.");
        queue.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task PublishAsync_ResolverReadsTenant_UsesResolvedTenant()
    {
        // Arrange
        var queue = Substitute.For<IBackgroundJobQueue>();
        IReadOnlyList<BackgroundJobRequest>? enqueued = null;
        queue.EnqueueManyAsync(Arg.Do<IReadOnlyList<BackgroundJobRequest>>(requests => enqueued = requests), Arg.Any<CancellationToken>())
            .Returns([1L]);
        await using var provider = Services(queue, services =>
            services.AddOutboxJobSubscription("x.happened", message => new FirstPayload(message.Id), _ => 31));
        var publisher = provider.GetRequiredService<JobQueueIntegrationEventPublisher>();

        // Act
        await publisher.PublishAsync(new OutboxMessageStub(80, "x.happened", "{}", 0), TestContext.Current.CancellationToken);

        // Assert
        enqueued.Should().ContainSingle().Which.Scope.TenantId.Should().Be(31);
    }

    [Fact]
    public async Task PublishAsync_JobsEnqueued_CountsThemTaggedWithEventType()
    {
        // Arrange
        var queue = Substitute.For<IBackgroundJobQueue>();
        queue.EnqueueManyAsync(Arg.Any<IReadOnlyList<BackgroundJobRequest>>(), Arg.Any<CancellationToken>())
            .Returns([1L, 2L]);
        await using var provider = Services(queue, services =>
        {
            services.AddOutboxJobSubscription("x.happened", message => new FirstPayload(message.Id));
            services.AddOutboxJobSubscription("x.happened", message => new SecondPayload(message.Id));
        });
        using var fanOut = new FanOutJobsListener(provider.GetRequiredService<IMeterFactory>());
        var publisher = provider.GetRequiredService<JobQueueIntegrationEventPublisher>();

        // Act
        await publisher.PublishAsync(new OutboxMessageStub(81, "x.happened", "{}", 5), TestContext.Current.CancellationToken);

        // Assert
        var measurement = fanOut.Measurements.Should().ContainSingle().Subject;
        measurement.Value.Should().Be(2L);
        measurement.Tags.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["endatix.outbox.event_type"] = "x.happened",
        });
    }

    private static ServiceProvider Services(IBackgroundJobQueue queue, Action<IServiceCollection> subscribe)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMetrics();
        services.AddSingleton(queue);
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        services.AddScoped<JobQueueIntegrationEventPublisher>();
        subscribe(services);
        return services.BuildServiceProvider();
    }

    /// <summary>Records the fan-out counter of one service provider's meters only, as tests run in parallel.</summary>
    private sealed class FanOutJobsListener : IDisposable
    {
        private readonly MeterListener _listener = new();

        public FanOutJobsListener(IMeterFactory meterFactory)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name == "endatix.outbox.fanout.jobs" && instrument.Meter.Scope == meterFactory)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
                Measurements.Add(new FanOutMeasurement(value, tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value))));
            _listener.Start();
        }

        public List<FanOutMeasurement> Measurements { get; } = [];

        public void Dispose() => _listener.Dispose();
    }

    private sealed record FanOutMeasurement(long Value, Dictionary<string, object?> Tags);

    internal sealed record FirstPayload(long OutboxMessageId) : IBackgroundJobPayload
    {
        public static string JobType => "S1";
    }

    internal sealed record SecondPayload(long OutboxMessageId) : IBackgroundJobPayload
    {
        public static string JobType => "S2";
    }
}
