using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Framework.FeatureFlags;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// Every module's outbox work is delivered as background jobs: with every flag on, each job the relay can enqueue has a
/// handler on the host, so no subscriber's work is marked sent and never done.
/// </summary>
[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class OutboxWorkCoverageTests(DbIntegrationFixture fixture)
{
    [Fact]
    public async Task Host_with_every_module_on_has_a_job_handler_for_every_subscription()
    {
        // Arrange — the catalogue, so a module added later is covered without editing this test.
        var ct = TestContext.Current.CancellationToken;
        var everyFlagOn = FeatureFlagCatalogue.Definitions.ToDictionary(
            definition => $"Endatix:FeatureFlags:{definition.ConfigKey}", _ => (string?)"true");
        await using var host = await FanOutHost.StartAsync(
            fixture, new FanOutHostSetup(_ => { }) { Settings = everyFlagOn }, ct);
        using var scope = host.Services.CreateScope();

        // Act
        var jobTypes = host.Services.GetServices<OutboxJobSubscription>()
            .Select(subscription => subscription.JobType)
            .Distinct()
            .ToList();

        // Assert
        jobTypes.Should().Contain(["WebHookDelivery", "ReportingFlattenSubmission", "AudienceDeleteFormAudience"]);
        jobTypes.Should().AllSatisfy(jobType =>
            scope.ServiceProvider.GetKeyedService<IBackgroundJobHandler>(jobType).Should().NotBeNull(jobType));
    }
}
