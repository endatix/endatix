using System.Reflection;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Modules.Audience;
using Endatix.Modules.Jobs;
using Endatix.Modules.Reporting;
using Endatix.Outbox.Engine;

namespace Endatix.Infrastructure.Tests.Architecture;

/// <summary>
/// The relay hands every outbox row to the job queue, so each subscriber gets its own job, retries and dead letter.
/// A second publisher, or a handler the relay runs itself, would bring back delivery that has none of them.
/// </summary>
public sealed class OutboxDeliveryArchitectureTests
{
    private static readonly Assembly[] _endatixAssemblies =
    [
        typeof(JobQueueIntegrationEventPublisher).Assembly,
        typeof(JobsModule).Assembly,
        typeof(ReportingModule).Assembly,
        typeof(AudienceModule).Assembly,
    ];

    [Fact]
    public void IntegrationEventPublishers_InEndatixAssemblies_AreOnlyTheJobQueuePublisher()
    {
        // Arrange
        var publisher = typeof(IIntegrationEventPublisher);

        // Act
        var publishers = _endatixAssemblies
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsAbstract: false, IsInterface: false } && publisher.IsAssignableFrom(type));

        // Assert
        publishers.Should().ContainSingle().Which.Should().Be<JobQueueIntegrationEventPublisher>();
    }

    [Theory]
    [InlineData("IOutboxIntegrationEventHandler")]
    [InlineData("WebHookOutboxIntegrationEventHandler")]
    [InlineData("CompositeIntegrationEventPublisher")]
    [InlineData("IBestEffortOutboxHandler")]
    public void InlineDeliveryTypes_InEndatixAssemblies_DoNotExist(string removedType)
    {
        // Arrange
        var types = _endatixAssemblies.SelectMany(assembly => assembly.GetTypes());

        // Act
        var found = types.Where(type => type.Name == removedType);

        // Assert
        found.Should().BeEmpty();
    }
}
