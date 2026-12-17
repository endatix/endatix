using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Modules.Audience.Features.BackgroundJobs;
using Endatix.Modules.Audience.Features.Forms;
using Endatix.Modules.Audience.Features.TestSubmissions;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Modules.Audience.Tests.Features.BackgroundJobs;

public sealed class AudienceSubscriptionsTests
{
    [Fact]
    public void AddAudienceOutboxWork_Default_SubscribesExactlyEachWorksEventsToItsJob()
    {
        // Arrange
        var services = new ServiceCollection();
        var works = new (IReadOnlyCollection<string> EventTypes, string JobType)[]
        {
            (DeleteFormAudienceOutboxHandler.HandledEventTypes, DeleteFormAudienceOutboxHandler.JobType),
            (ReleaseLinkOnTestMarkOutboxHandler.HandledEventTypes, ReleaseLinkOnTestMarkOutboxHandler.JobType),
        };

        // Act
        services.AddAudienceOutboxWork();
        var subscriptions = services.BuildServiceProvider().GetRequiredService<OutboxSubscriptions>();

        // Assert — every event a work handles is subscribed by its job type, and by nothing else here.
        foreach (var (eventTypes, jobType) in works)
        {
            eventTypes.Should().AllSatisfy(eventType =>
                subscriptions.For(eventType).Select(subscription => subscription.JobType).Should().Contain(jobType));
        }

        works.SelectMany(work => work.EventTypes).Distinct().SelectMany(subscriptions.For)
            .Select(subscription => subscription.JobType)
            .Should().BeEquivalentTo(works.Select(work => work.JobType));
    }

    [Fact]
    public void AddAudienceOutboxWork_Default_DeclaresTheTunedSettingsForEveryAudienceJobType()
    {
        // Arrange
        var services = new ServiceCollection();
        var tuned = new BackgroundJobTypeDefaults
        {
            MaxAttempts = 5,
            MaxRuntimeMinutes = 10,
            BackoffBaseSeconds = 10,
            BackoffCapSeconds = 600,
            RetentionDays = 3,
            MaxConcurrency = 2,
        };

        // Act
        services.AddAudienceOutboxWork();
        using var provider = services.BuildServiceProvider();

        // Assert — every host gets these, whatever its configuration holds.
        var declared = provider.GetServices<BackgroundJobTypeDefaults>().ToList();
        declared.Select(defaults => defaults.JobType).Should().BeEquivalentTo(
            DeleteFormAudienceOutboxHandler.JobType, ReleaseLinkOnTestMarkOutboxHandler.JobType);
        declared.Should().AllSatisfy(defaults =>
            defaults.Should().BeEquivalentTo(tuned, options => options.Excluding(value => value.JobType)));
    }
}
