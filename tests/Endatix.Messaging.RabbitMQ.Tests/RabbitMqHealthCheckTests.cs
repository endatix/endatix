using Endatix.Hosting.Builders;
using Endatix.Hosting.HealthChecks;
using Endatix.Messaging.RabbitMQ;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Endatix.Messaging.Tests;

[Collection(nameof(RabbitMqFixture))]
public sealed class RabbitMqHealthCheckTests(RabbitMqFixture fixture)
{
    [Theory]
    [InlineData(true, HealthStatus.Healthy)]
    [InlineData(false, HealthStatus.Unhealthy)]
    public async Task CheckHealth_BrokerReachability_ReportedByReadinessProbe(bool reachable, HealthStatus expected)
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_ => new RabbitMqTransport(reachable ? fixture.Endpoint : new Uri("amqp://127.0.0.1:1")));
        var builder = new EndatixBuilder(services, new ConfigurationBuilder().Build());
        builder.HealthChecks.AddRabbitMq();
        await using var provider = services.BuildServiceProvider();

        // Act
        var result = await provider.GetRequiredService<HealthCheckService>().CheckHealthAsync(
            registration => registration.Tags.Contains(HealthCheckTags.Ready), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(expected, result.Entries["rabbitmq"].Status);
    }
}
