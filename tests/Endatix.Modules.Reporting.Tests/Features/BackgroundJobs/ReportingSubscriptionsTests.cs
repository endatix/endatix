using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Modules.Reporting.Features.BackgroundJobs;
using Endatix.Modules.Reporting.Features.Outbox;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Modules.Reporting.Tests.Features.BackgroundJobs;

public sealed class ReportingSubscriptionsTests
{
    [Fact]
    public void Subscriptions_MatchWorkEventTypes()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddReportingOutboxWork();
        var subscriptions = services.BuildServiceProvider().GetRequiredService<OutboxSubscriptions>();
        var works = new (IReadOnlyCollection<string> EventTypes, string JobType)[]
        {
            (CompileFormSchemaOutboxHandler.HandledEventTypes, CompileFormSchemaOutboxHandler.JobType),
            (FlattenSubmissionOutboxHandler.HandledEventTypes, FlattenSubmissionOutboxHandler.JobType),
            (SeedDefaultExportFormatsOutboxHandler.HandledEventTypes, SeedDefaultExportFormatsOutboxHandler.JobType),
            (SyncFormDeletionOutboxHandler.HandledEventTypes, SyncFormDeletionOutboxHandler.JobType),
            (SyncSubmissionDeletionOutboxHandler.HandledEventTypes, SyncSubmissionDeletionOutboxHandler.JobType),
            (RebuildSearchCopyOutboxHandler.HandledEventTypes, RebuildSearchCopyOutboxHandler.JobType),
        };

        // Act
        var subscribed = works.ToDictionary(
            work => work.JobType,
            work => work.EventTypes.Where(eventType =>
                subscriptions.For(eventType).Any(subscription => subscription.JobType == work.JobType)).ToList());

        // Assert — every event a work handles is subscribed by its job type, and by nothing else here.
        foreach (var (eventTypes, jobType) in works)
        {
            subscribed[jobType].Should().BeEquivalentTo(eventTypes);
        }

        var allWorkEvents = works.SelectMany(work => work.EventTypes).Distinct().ToList();
        allWorkEvents.SelectMany(subscriptions.For).Select(subscription => subscription.JobType)
            .Should().OnlyContain(jobType => jobType.StartsWith("Reporting", StringComparison.Ordinal));
    }

    [Fact]
    public void AddReportingOutboxWork_Default_DeclaresTheTunedSettingsForEveryReportingJobType()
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
        services.AddReportingOutboxWork();
        using var provider = services.BuildServiceProvider();

        // Assert — every host gets these, whatever its configuration holds.
        var declared = provider.GetServices<BackgroundJobTypeDefaults>().ToList();
        declared.Select(defaults => defaults.JobType).Should().BeEquivalentTo(
            CompileFormSchemaOutboxHandler.JobType,
            FlattenSubmissionOutboxHandler.JobType,
            SeedDefaultExportFormatsOutboxHandler.JobType,
            SyncFormDeletionOutboxHandler.JobType,
            SyncSubmissionDeletionOutboxHandler.JobType,
            RebuildSearchCopyOutboxHandler.JobType);
        declared.Should().AllSatisfy(defaults =>
            defaults.Should().BeEquivalentTo(tuned, options => options.Excluding(value => value.JobType)));
    }
}
