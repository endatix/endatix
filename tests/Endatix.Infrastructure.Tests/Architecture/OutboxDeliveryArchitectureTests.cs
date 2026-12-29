using System.Reflection;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.DependencyModel;

namespace Endatix.Infrastructure.Tests.Architecture;

/// <summary>
/// The relay hands every outbox row to the job queue, or to each subscriber's broker queue, so each subscriber gets its
/// own retries and dead letter. Another publisher, or a handler the relay runs itself, would bring back delivery that has
/// none of them.
/// </summary>
public sealed class OutboxDeliveryArchitectureTests
{
    // The Endatix.Hosting project reference reaches every product assembly the host composes, so a new module is
    // scanned without a change here.
    private static readonly Assembly[] _endatixAssemblies = DependencyContext.Default!.RuntimeLibraries
        .Where(library => library.Type == "project"
            && library.Name.StartsWith("Endatix.", StringComparison.Ordinal)
            && !library.Name.Contains("Tests", StringComparison.Ordinal))
        .Select(library => Assembly.Load(new AssemblyName(library.Name)))
        .ToArray();

    [Fact]
    public void EndatixAssemblies_ScannedByTheseTests_IncludeEveryProductLayer()
    {
        // Arrange
        string[] expected =
        [
            "Endatix.Core", "Endatix.Framework", "Endatix.Infrastructure", "Endatix.Api", "Endatix.Hosting",
            "Endatix.Modules.Jobs", "Endatix.Modules.Jobs.Api", "Endatix.Modules.Reporting",
            "Endatix.Modules.Audience",
        ];

        // Act
        var names = _endatixAssemblies.Select(assembly => assembly.GetName().Name);

        // Assert
        names.Should().Contain(expected);
    }

    [Fact]
    public void IntegrationEventPublishers_InEndatixAssemblies_AreOnlyTheJobQueueAndBrokerPublishers()
    {
        // Arrange
        var publisher = typeof(IIntegrationEventPublisher);

        // Act
        var publishers = _endatixAssemblies
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type is { IsAbstract: false, IsInterface: false } && publisher.IsAssignableFrom(type));

        // Assert
        publishers.Should().BeEquivalentTo([typeof(JobQueueIntegrationEventPublisher), typeof(BrokerIntegrationEventPublisher)]);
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
