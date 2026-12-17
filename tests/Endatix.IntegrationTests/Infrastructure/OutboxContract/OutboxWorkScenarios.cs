namespace Endatix.IntegrationTests.Infrastructure.OutboxContract;

/// <summary>
/// Every handler's scenario, found in this assembly: a top-level class that implements
/// <see cref="IOutboxWorkScenario"/>. The self-test's broken handlers nest theirs, so the contract test never runs them.
/// </summary>
internal static class OutboxWorkScenarios
{
    private static readonly Lazy<IReadOnlyDictionary<string, IOutboxWorkScenario>> _all = new(Discover);

    public static IReadOnlyCollection<string> JobTypes => [.. _all.Value.Keys.Order(StringComparer.Ordinal)];

    public static IOutboxWorkScenario For(string jobType) => _all.Value[jobType];

    // Thrown here, a mistake names the scenarios; thrown by ToDictionary, it fails test discovery without a name.
    private static IReadOnlyDictionary<string, IOutboxWorkScenario> Discover()
    {
        var scenarios = typeof(IOutboxWorkScenario).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false, IsNested: false } && typeof(IOutboxWorkScenario).IsAssignableFrom(type))
            .Select(type => (IOutboxWorkScenario)Activator.CreateInstance(type)!)
            .ToList();
        var shared = scenarios.GroupBy(scenario => scenario.JobType).Where(group => group.Count() > 1).ToList();
        if (shared.Count > 0)
        {
            throw new InvalidOperationException(
                $"More than one scenario for a job type: {string.Join("; ", shared.Select(group => $"{group.Key}: {string.Join(", ", group.Select(scenario => scenario.GetType().Name))}"))}");
        }

        var skipsAll = scenarios.Where(scenario => Enum.GetValues<OutboxWorkCase>().All(scenario.Skips.ContainsKey)).ToList();
        if (skipsAll.Count > 0)
        {
            throw new InvalidOperationException(
                $"A scenario skips every case, so its handler is not tested: {string.Join(", ", skipsAll.Select(scenario => scenario.GetType().Name))}");
        }

        return scenarios.ToDictionary(scenario => scenario.JobType, StringComparer.Ordinal);
    }
}
