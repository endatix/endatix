using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Infrastructure.Tests.Features.Outbox;
using Endatix.Infrastructure.Tests.Features.ReCaptcha;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Tests.Features.WebHooks;

public sealed class WebHookSubscriptionsStartupCheckTests
{
    [Fact]
    public async Task StartAsync_WebHookTypeWithoutASubscription_LogsAWarningForIt()
    {
        // Arrange
        var logger = new RecordingLogger<WebHookSubscriptionsStartupCheck>();
        WebHookSubscriptionsStartupCheck check = new(
            SubscribedTo(WebHookEvents.EventTypes.Where(type => type != "submission.closed")), logger);

        // Act
        await check.StartAsync(CancellationToken.None);

        // Assert
        logger.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task StartAsync_EveryWebHookTypeSubscribed_LogsNothing()
    {
        // Arrange
        var logger = new RecordingLogger<WebHookSubscriptionsStartupCheck>();
        WebHookSubscriptionsStartupCheck check = new(SubscribedTo(WebHookEvents.EventTypes), logger);

        // Act
        await check.StartAsync(CancellationToken.None);

        // Assert
        logger.Entries.Should().BeEmpty();
    }

    private static OutboxSubscriptions SubscribedTo(IEnumerable<string> eventTypes)
    {
        var services = new ServiceCollection();
        foreach (var eventType in eventTypes)
        {
            services.AddOutboxJobSubscription(
                eventType, message => new JobQueueIntegrationEventPublisherTests.FirstPayload(message.Id));
        }

        return services.BuildServiceProvider().GetRequiredService<OutboxSubscriptions>();
    }
}
