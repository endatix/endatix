using Endatix.Infrastructure.Features.Outbox;
using Endatix.Messaging;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Tests.Features.Outbox;

public sealed class BrokerOutboxDeliveryRegistrationTests
{
    [Fact]
    public async Task AddEndatixOutboxRelay_NoDeliveryChosen_DeliversToTheJobQueueWithoutReadingTheBody()
    {
        // Arrange
        var services = Services();

        // Act
        services.AddEndatixOutboxRelay();

        // Assert
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        services.Where(descriptor => descriptor.ServiceType == typeof(IIntegrationEventPublisher))
            .Should().ContainSingle().Which.ImplementationType.Should().Be<JobQueueIntegrationEventPublisher>();
        scope.ServiceProvider.GetRequiredService<IOutboxRelayGate>().Should().BeOfType<EndatixOutboxRelayGate>();
        provider.GetRequiredService<IOptions<OutboxSqlOptions>>().Value.ReadMessageBody.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UseBrokerOutboxDelivery_CalledAroundTheRelay_DeliversOnlyThroughTheBrokerAndReadsTheBody(bool relayFirst)
    {
        // Arrange
        var services = Services();
        services.AddSingleton<IMessagePublisher>(new FakeMessagePublisher());

        // Act
        if (relayFirst)
        {
            services.AddEndatixOutboxRelay();
        }

        services.UseBrokerOutboxDelivery();
        services.AddEndatixOutboxRelay();
        services.UseBrokerOutboxDelivery();

        // Assert
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        services.Where(descriptor => descriptor.ServiceType == typeof(IIntegrationEventPublisher))
            .Should().ContainSingle().Which.ImplementationType.Should().Be<BrokerIntegrationEventPublisher>();
        scope.ServiceProvider.GetRequiredService<IIntegrationEventPublisher>().Should().BeOfType<BrokerIntegrationEventPublisher>();
        scope.ServiceProvider.GetRequiredService<IOutboxRelayGate>().Should().BeOfType<BrokerOutboxRelayGate>();
        provider.GetRequiredService<IOptions<OutboxSqlOptions>>().Value.ReadMessageBody.Should().BeTrue();
        services.Where(descriptor => descriptor.ImplementationType == typeof(BrokerOutboxDeliveryStartupCheck))
            .Should().ContainSingle();
    }

    [Fact]
    public async Task UseBrokerOutboxDelivery_NoMessagePublisher_HostRefusesToStart()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        builder.Services.UseBrokerOutboxDelivery();
        using var host = builder.Build();

        // Act
        var start = () => host.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        (await start.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Be(BrokerOutboxDeliveryStartupCheck.NO_BROKER_MESSAGE);
    }

    [Fact]
    public async Task StartAsync_MessagePublisherRegistered_Starts()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddSingleton<IMessagePublisher>(new FakeMessagePublisher());
        await using var provider = services.BuildServiceProvider();
        var check = new BrokerOutboxDeliveryStartupCheck(provider.GetRequiredService<IServiceProviderIsService>());

        // Act
        var start = () => check.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        await start.Should().NotThrowAsync();
    }

    private static ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        return services;
    }
}
