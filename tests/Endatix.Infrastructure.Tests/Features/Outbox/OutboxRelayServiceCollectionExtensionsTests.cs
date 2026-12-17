using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Tests.Features.Outbox;

public sealed class OutboxRelayServiceCollectionExtensionsTests
{
    [Fact]
    public void AddEndatixOutboxRelay_Default_RegistersOnlyTheJobQueuePublisher()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddEndatixOutboxRelay();

        // Assert
        services.Where(descriptor => descriptor.ServiceType == typeof(IIntegrationEventPublisher))
            .Should().ContainSingle()
            .Which.ImplementationType.Should().Be<JobQueueIntegrationEventPublisher>();
    }
}
