using Endatix.Infrastructure.Features.Outbox;

namespace Endatix.Infrastructure.Tests.Features.Outbox;

public sealed class OutboxSubscriberQueuesTests
{
    [Fact]
    public void All_SubscriberOfSeveralEventTypes_ListsItsQueueOnce()
    {
        // Arrange
        var queues = new OutboxSubscriberQueues(BrokerIntegrationEventPublisherTests.Subscriptions(
            ("x.happened", "S1"), ("y.happened", "S1"), ("y.happened", "S2")));

        // Act
        var all = queues.All;

        // Assert
        all.Should().Equal("S1", "S2");
    }

    [Fact]
    public void For_EventType_IsTheQueueOfEachOfItsSubscribers()
    {
        // Arrange
        var queues = new OutboxSubscriberQueues(BrokerIntegrationEventPublisherTests.Subscriptions(
            ("x.happened", "S1"), ("y.happened", "S2"), ("y.happened", "S3")));

        // Act
        var forY = queues.For("y.happened");

        // Assert
        forY.Should().Equal("S2", "S3");
    }
}
