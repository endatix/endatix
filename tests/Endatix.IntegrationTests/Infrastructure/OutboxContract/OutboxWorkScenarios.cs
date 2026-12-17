namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

/// <summary>
/// Every handler's scenario, found in this assembly: a top-level class that implements
/// <see cref="IOutboxWorkScenario"/>. The self-test's broken handlers nest theirs, so the contract test never runs them.
/// </summary>
internal static class OutboxWorkScenarios
{
    private static readonly Lazy<IReadOnlyDictionary<string, IOutboxWorkScenario>> _all = new(() =>
        typeof(IOutboxWorkScenario).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false, IsNested: false } && typeof(IOutboxWorkScenario).IsAssignableFrom(type))
            .Select(type => (IOutboxWorkScenario)Activator.CreateInstance(type)!)
            .ToDictionary(scenario => scenario.JobType, StringComparer.Ordinal));

    public static IReadOnlyCollection<string> JobTypes => [.. _all.Value.Keys.Order(StringComparer.Ordinal)];

    public static IOutboxWorkScenario For(string jobType) => _all.Value[jobType];
}
