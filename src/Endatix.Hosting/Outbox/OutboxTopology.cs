using System.Security.Cryptography;
using System.Text;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Messaging;
using Microsoft.Extensions.Configuration;

namespace Endatix.Hosting.Outbox;

internal sealed class OutboxTopology(OutboxSubscriptions local, IEnumerable<OutboxBinding> declarations, IConfiguration config) : IMessageTopology
{
    public IReadOnlyList<Subscription> All { get; } = declarations
        .Concat(local.All.Select(item => new OutboxBinding(item.JobType, item.EventType)))
        .Concat(Configured(config))
        .GroupBy(binding => binding.JobType, StringComparer.Ordinal)
        .Select(group => new Subscription(Queue(group.Key), group.Select(binding => ExactTopic(binding.EventType)).Distinct(StringComparer.Ordinal).ToArray()))
        .ToArray();

    internal static string Queue(string jobType)
    {
        if (string.IsNullOrWhiteSpace(jobType) || jobType.Length > 128 || jobType.EndsWith(' '))
        {
            throw new InvalidOperationException("An outbox subscription must name a valid job type.");
        }
        var name = $"outbox.{jobType}.events";
        return Encoding.UTF8.GetByteCount(name) <= 251 ? name :
            $"outbox-id.{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(jobType)))}.events";
    }

    private static string ExactTopic(string topic) =>
        string.IsNullOrWhiteSpace(topic) || topic.Split('.').Any(word => word is "*" or "#")
            ? throw new InvalidOperationException("Outbox subscriptions require exact event types.")
            : topic;

    private static IEnumerable<OutboxBinding> Configured(IConfiguration config) =>
        config.GetSection("Endatix:Outbox:Subscriptions").GetChildren().SelectMany(section =>
            section.Get<string[]>()!.Select(topic => new OutboxBinding(section.Key, topic)));
}
