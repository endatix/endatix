using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>Declares module subscriptions independently of which handlers run on this host.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0007")]
public static class OutboxTopologyRegistration
{
    /// <summary>Copies the subscription declarations without installing their planners or job handlers on this host.</summary>
    public static void AddOutboxTopology(this IServiceCollection services, Action<IServiceCollection> registerSubscriptions)
    {
        var registrations = new ServiceCollection();
        registerSubscriptions(registrations);
        foreach (var binding in registrations.Select(descriptor => descriptor.ImplementationInstance).OfType<OutboxJobSubscription>())
        {
            services.AddSingleton(new OutboxBinding(binding.JobType, binding.EventType));
        }
    }
}

internal sealed record OutboxBinding(string JobType, string EventType);
