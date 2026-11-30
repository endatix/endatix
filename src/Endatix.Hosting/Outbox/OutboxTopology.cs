using Endatix.Infrastructure.Features.Outbox;
using Endatix.Messaging;
using Microsoft.Extensions.Configuration;

namespace Endatix.Hosting.Outbox;

internal sealed class OutboxTopology(IEnumerable<OutboxBinding> declarations, IConfiguration config) : IMessageTopology
{
    public IReadOnlyList<Subscription> All { get; } = declarations
        .Concat(Configured(config))
        .GroupBy(binding => binding.JobType, StringComparer.Ordinal)
        .Select(group => new Subscription(Queue(group.Key), group.Select(binding => binding.EventType).Distinct(StringComparer.Ordinal).ToArray()))
        .ToArray();

    internal static string Queue(string jobType)
    {
        if (string.IsNullOrWhiteSpace(jobType) || jobType.Length > 128 || jobType.EndsWith(' '))
        {
            throw new InvalidOperationException("An outbox subscription must name a valid job type.");
        }
        return $"outbox.{jobType}";
    }

    private static IEnumerable<OutboxBinding> Configured(IConfiguration config) =>
        config.GetSection("Endatix:Outbox:Subscriptions").GetChildren().SelectMany(section =>
            section.Get<string[]>()!.Select(topic => new OutboxBinding(section.Key, topic)));
}
