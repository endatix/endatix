using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Endatix.Infrastructure.Tests.Features.Outbox;

public sealed class OutboxRelayServiceCollectionExtensionsTests
{
    [Theory]
    [InlineData(false, OutboxDeliveryMode.Inline)]
    [InlineData(true, OutboxDeliveryMode.JobQueue)]
    public void Delivery_LegacySetting_SelectsOriginalMode(bool enabled, OutboxDeliveryMode expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["DeliverToJobQueue"] = enabled.ToString() }).Build();
        var options = config.Get<OutboxDeliveryOptions>()!;

        options.EffectiveDelivery.Should().Be(expected);
    }

    [Fact]
    public void Delivery_ExplicitBroker_TakesPrecedenceOverLegacySetting()
    {
        var options = new OutboxDeliveryOptions { Delivery = OutboxDeliveryMode.Broker, DeliverToJobQueue = true };

        options.EffectiveDelivery.Should().Be(OutboxDeliveryMode.Broker);
    }

    [Fact]
    public void AddEndatixOutboxRelay_Default_RegistersSubscriptionCheckBeforeRelay()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddEndatixOutboxRelay();

        // Assert — hosted services start in registration order, so the check fails startup before the relay claims.
        var hostedServices = services
            .Where(descriptor => descriptor.ServiceType == typeof(IHostedService))
            .Select(descriptor => descriptor.ImplementationType)
            .ToList();
        hostedServices.Should().Contain(typeof(OutboxRelayBackgroundService));
        hostedServices.IndexOf(typeof(OutboxSubscriptionsStartupCheck))
            .Should().BeLessThan(hostedServices.IndexOf(typeof(OutboxRelayBackgroundService)));
    }
}
