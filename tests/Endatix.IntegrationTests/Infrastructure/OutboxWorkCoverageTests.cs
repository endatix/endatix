using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Framework.FeatureFlags;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.IntegrationTests.Infrastructure.Jobs;
using Endatix.IntegrationTests.Infrastructure.OutboxContract;
using Endatix.IntegrationTests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.IntegrationTests;

/// <summary>
/// Every module's outbox work is delivered as background jobs: with every flag on, each job the relay can enqueue has a
/// handler on the host, so no subscriber's work is marked sent and never done, and a scenario the outbox handler
/// contract runs it through.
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
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartWithEveryModuleOnAsync(ct);
        using var scope = host.Services.CreateScope();

        // Act
        var jobTypes = SubscribedJobTypes(host);

        // Assert
        jobTypes.Should().Contain(["WebHookDelivery", "ReportingFlattenSubmission", "AudienceDeleteFormAudience"]);
        jobTypes.Should().AllSatisfy(jobType =>
            scope.ServiceProvider.GetKeyedService<IBackgroundJobHandler>(jobType).Should().NotBeNull(jobType));
    }

    [Fact]
    public async Task Every_subscribed_job_type_has_an_outbox_handler_contract_scenario()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartWithEveryModuleOnAsync(ct);

        // Act
        var jobTypes = SubscribedJobTypes(host);

        // Assert — a new handler fails here until it has a scenario in Infrastructure/OutboxContract.
        OutboxWorkScenarios.JobTypes.Should().BeEquivalentTo(jobTypes);
    }

    // The catalogue, so a module added later is covered without editing this test.
    private Task<FanOutHost> StartWithEveryModuleOnAsync(CancellationToken ct) =>
        FanOutHost.StartAsync(
            fixture,
            new FanOutHostSetup(_ => { })
            {
                Settings = FeatureFlagCatalogue.Definitions.ToDictionary(
                    definition => $"Endatix:FeatureFlags:{definition.ConfigKey}", _ => (string?)"true"),
            },
            ct);

    private static List<string> SubscribedJobTypes(FanOutHost host) =>
        [.. host.Services.GetServices<OutboxJobSubscription>().Select(subscription => subscription.JobType).Distinct()];
}
