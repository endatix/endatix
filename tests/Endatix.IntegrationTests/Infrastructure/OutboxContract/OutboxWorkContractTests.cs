using Endatix.IntegrationTests.Infrastructure.OutboxContract;
using Endatix.IntegrationTests.Shared;

namespace Endatix.IntegrationTests;

/// <summary>
/// Outbox work runs at least once: every registered handler is run through a second delivery, a second run, a host
/// shutdown mid-run and a permanent error, from its scenario, on a host with every module on.
/// </summary>
[Collection(nameof(JobsDbTestCollection))]
[Trait("Category", "Infrastructure")]
[Trait("Priority", "P1")]
[Trait("Lane", "Jobs")]
public sealed class OutboxWorkContractTests(DbIntegrationFixture fixture)
{
    public static TheoryData<string, OutboxWorkCase> Cases()
    {
        TheoryData<string, OutboxWorkCase> cases = [];
        foreach (var jobType in OutboxWorkScenarios.JobTypes)
        {
            foreach (var outboxCase in Enum.GetValues<OutboxWorkCase>())
            {
                cases.Add(jobType, outboxCase);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Outbox_handler_meets_the_at_least_once_contract(string jobType, OutboxWorkCase outboxCase)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var scenario = OutboxWorkScenarios.For(jobType);
        if (scenario.Skips.TryGetValue(outboxCase, out var reason))
        {
            Assert.Skip($"{jobType} skips {outboxCase}: {reason}");
        }

        await using var host = await ContractHost.StartAsync(fixture, addServices: null, ct);

        // Act
        var violations = await OutboxWorkCases.RunAsync(outboxCase, host, scenario, ct);
        TestContext.Current.TestOutputHelper?.WriteLine($"{jobType} {outboxCase}: {(violations.Count == 0 ? "met" : string.Join("; ", violations))}");

        // Assert
        violations.Should().BeEmpty();
    }
}
