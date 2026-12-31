using System.Diagnostics.CodeAnalysis;
using Endatix.Infrastructure.FeatureFlags;
using Endatix.Infrastructure.Features.WebHooks;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OpenFeature;
using OpenFeature.Hosting;
using OpenFeature.Hosting.Providers.Memory;
using OpenFeature.Providers.Memory;

namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>
/// Endatix-side wiring for the <c>Endatix.Outbox.Engine</c> relay (Stage 1: in-process, webhook delivery, no
/// DAPR). Registers the engine relay loop, binds <see cref="OutboxOptions"/> from <c>Endatix:Outbox</c>, the
/// integration-event publisher that hands every message to the job queue, and the OpenFeature gate provider. The
/// per-provider claim store (<c>AddSqlOutboxClaimStore</c>) is registered by the active persistence builder, because
/// the dialect and connection type are provider-specific.
/// </summary>
public static class OutboxRelayServiceCollectionExtensions
{
    /// <summary>The setting that decides whether this host relays the outbox; true when unset.</summary>
    public const string RUN_IN_PROCESS_KEY = "Endatix:Outbox:RunInProcess";

    /// <summary>
    /// Registers the in-process outbox relay: the engine loop + gate, <see cref="OutboxOptions"/> bound from
    /// the <c>Endatix:Outbox</c> config section, the job-queue <see cref="IIntegrationEventPublisher"/>, and the
    /// OpenFeature provider seeding the <c>outbox-relay-in-process</c> flag.
    /// Safe to call multiple times (e.g. once per DbContext persistence registration).
    /// </summary>
    public static IServiceCollection AddEndatixOutboxRelay(this IServiceCollection services)
    {
        if (IsRelayRegistered(services))
        {
            return services;
        }

        AddGatedRelay(services);
        services.AddOptions<OutboxOptions>().BindConfiguration("Endatix:Outbox");
        services.AddHostedService<WebHookSubscriptionsStartupCheck>();
        services.TryAddSingleton<OutboxSubscriptions>();
        services.AddScoped<IIntegrationEventPublisher, JobQueueIntegrationEventPublisher>();
        services.AddMetrics();
        services.AddEndatixOpenFeature();

        return services;
    }

    /// <summary>
    /// Delivers the outbox through a message broker instead of the job queue: each row's small body, as a CloudEvent, to
    /// the queue of each of its subscribers (<see cref="OutboxSubscriberQueues"/>), through the host's
    /// <see cref="Endatix.Messaging.IMessagePublisher"/>. The relay claims rows only while that publisher can publish and
    /// <c>Endatix:Outbox:RunInProcess</c> is on, and the claim store reads the rows' message body.
    /// </summary>
    /// <remarks>
    /// The job queue stays the delivery unless a host calls this. A host that calls it without registering an
    /// <c>IMessagePublisher</c>, such as with <c>AddRabbitMqMessaging()</c>, refuses to start: there is no switch back
    /// to the job queue. The queues must exist already; the app never creates them. Call it before or after the
    /// persistence registration, once or more.
    /// </remarks>
    [Experimental("ENDATIX0015")]
    public static IServiceCollection UseBrokerOutboxDelivery(this IServiceCollection services)
    {
        services.AddEndatixOutboxRelay();
        AddBrokerStartupCheck(services);
        services.RemoveAll<IIntegrationEventPublisher>();
        services.AddScoped<IIntegrationEventPublisher, BrokerIntegrationEventPublisher>();
        services.RemoveAll<IOutboxRelayGate>();
        services.AddScoped<IOutboxRelayGate>(serviceProvider => ActivatorUtilities.CreateInstance<BrokerOutboxRelayGate>(
            serviceProvider,
            ActivatorUtilities.CreateInstance<OpenFeatureOutboxRelayGate>(serviceProvider)));
        services.TryAddSingleton<OutboxSubscriberQueues>();
        services.TryAddSingleton(TimeProvider.System);
        services.Configure<OutboxSqlOptions>(options => options.ReadMessageBody = true);

        return services;
    }

    // First of the hosted services, so the host refuses before the relay starts.
    private static void AddBrokerStartupCheck(IServiceCollection services)
    {
        if (!services.Any(descriptor => descriptor.ImplementationType == typeof(BrokerOutboxDeliveryStartupCheck)))
        {
            services.Insert(0, ServiceDescriptor.Singleton<IHostedService, BrokerOutboxDeliveryStartupCheck>());
        }
    }

    private static bool IsRelayRegistered(IServiceCollection services) =>
        services.Any(descriptor =>
            descriptor.ServiceType == typeof(IHostedService)
            && descriptor.ImplementationType == typeof(OutboxRelayBackgroundService));

    private static void AddGatedRelay(IServiceCollection services)
    {
        services.AddOutboxRelay(serviceProvider => ActivatorUtilities.CreateInstance<EndatixOutboxRelayGate>(
            serviceProvider,
            ActivatorUtilities.CreateInstance<OpenFeatureOutboxRelayGate>(serviceProvider)));
        services.AddSingleton<EndatixOutboxRelayGate.PauseState>();
    }

    /// <summary>
    /// Registers an OpenFeature in-memory provider that seeds <see cref="OutboxFlags.RelayInProcess"/> from
    /// <c>Endatix:Outbox:RunInProcess</c> (default <c>true</c>). Coexists with the existing
    /// <c>Microsoft.FeatureManagement</c> setup; OpenFeature is the go-forward switch for the relay. Swapping
    /// to flagd or a SaaS provider later is a provider-registration change only.
    /// </summary>
    public static IServiceCollection AddEndatixOpenFeature(this IServiceCollection services)
    {
        // AddOpenFeature registers the hosted lifecycle service itself; calling
        // AddHostedFeatureLifecycle() as well is obsolete as of OpenFeature 2.14.
        services.AddOpenFeature((OpenFeature.Hosting.OpenFeatureBuilder builder) =>
        {
            builder.AddInMemoryProvider(serviceProvider =>
            {
                var runInProcess = serviceProvider.GetService<IConfiguration>()?
                    .GetValue(RUN_IN_PROCESS_KEY, true) ?? true;

                return new Dictionary<string, Flag>
                {
                    [OutboxFlags.RelayInProcess] = new Flag<bool>(
                        new Dictionary<string, bool> { ["on"] = true, ["off"] = false },
                        runInProcess ? "on" : "off"),
                };
            });
        });

        UseSingleProcessShutdown(services);

        return services;
    }

    /// <summary>
    /// Decorates OpenFeature's <see cref="IFeatureLifecycleManager"/> with
    /// <see cref="SingleShutdownFeatureLifecycleManager"/>, so the process-wide
    /// <c>OpenFeature.Api</c> is shut down at most once no matter how many hosts stop.
    /// Idempotent: a second call finds the decorator already in place and does nothing.
    /// </summary>
    private static void UseSingleProcessShutdown(IServiceCollection services)
    {
        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(IFeatureLifecycleManager));

        // The decorator registers itself through a factory, so a null ImplementationType means
        // either that it is already installed or that OpenFeature changed how it registers the
        // manager — in both cases there is nothing safe to wrap.
        if (descriptor?.ImplementationType is null)
        {
            return;
        }

        var innerType = descriptor.ImplementationType;
        services.Remove(descriptor);
        services.Add(ServiceDescriptor.Describe(
            typeof(IFeatureLifecycleManager),
            serviceProvider => new SingleShutdownFeatureLifecycleManager(
                (IFeatureLifecycleManager)ActivatorUtilities.CreateInstance(serviceProvider, innerType)),
            descriptor.Lifetime));
    }
}
