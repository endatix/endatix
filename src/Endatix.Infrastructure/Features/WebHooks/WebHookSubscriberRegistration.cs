using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Features.WebHooks;
using Endatix.Infrastructure.Features.BackgroundJobs;
using Endatix.Infrastructure.Features.BackgroundJobs.Handlers;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Outbox.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Endatix.Infrastructure.Features.WebHooks;

internal enum WebHookSender { Unknown, Legacy, Rows, Paused }

internal sealed class WebHookDeliverySelection
{
    private int _sender;
    internal WebHookSender Sender => (WebHookSender)Volatile.Read(ref _sender);

    internal void Bind(WebHookSender sender)
    {
        if (Interlocked.CompareExchange(ref _sender, (int)sender, (int)WebHookSender.Unknown) != (int)WebHookSender.Unknown)
        {
            throw new InvalidOperationException("Webhook sender selection is fixed until restart.");
        }
    }
}

internal interface IRowWebHookChannel
{
    string PlanningJobType { get; }
    Task PlanAsync(IOutboxMessage message, CancellationToken ct);
    BackgroundJobRequest PlanningJob(IOutboxMessage message, JobScope scope);
    Task<JobOutcome> ConvertAsync(BackgroundJobContext job, CancellationToken ct);
}

internal static class WebHookSubscriberRegistration
{
    internal static void Register(IServiceCollection services, BackgroundJobTypeDefaults defaults)
    {
        services.TryAddSingleton<WebHookDeliverySelection>();
        services.TryAddScoped<WebHookGateProbe>();
        services.AddHostedService<WebHookAuthorityStartup>();
        RegisterAdmissionGate(services);
        RegisterLegacy(services);
        services.AddScoped<SelectedWebHookSubscriber>();
        services.AddScoped<IOutboxIntegrationEventHandler>(sp => sp.GetRequiredService<SelectedWebHookSubscriber>());
        // Registered by type, like AddBackgroundJobHandler<THandler, TPayload>, so the handler is identifiable.
        services.AddKeyedScoped<IBackgroundJobHandler, SelectedWebHookJob>(WebHookDeliveryPayload.JobType);
        services.AddScoped<IBackgroundJobHandler, SelectedWebHookJob>();
        services.AddBackgroundJobTypeDefaults(WebHookDeliveryPayload.JobType, defaults);
        foreach (var type in WebHookEvents.EventTypes)
        {
            services.AddSingleton(sp => Subscription(type, sp.GetRequiredService<WebHookDeliverySelection>()));
        }
    }

    private static void RegisterLegacy(IServiceCollection services)
    {
        services.AddScoped<BackgroundTaskWebHookService>();
        services.AddScoped<IWebHookService>(sp => sp.GetRequiredService<WebHookDeliverySelection>().Sender == WebHookSender.Legacy
            ? sp.GetRequiredService<BackgroundTaskWebHookService>()
            : throw new InvalidOperationException("The legacy webhook sender is unavailable. Submit webhook events through the outbox."));
        services.AddScoped<WebHookEndpointExpander>();
        services.AddScoped<WebHookOutboxIntegrationEventHandler>();
        services.AddScoped<WebHookDeliveryJobHandler>();
    }

    private static void RegisterAdmissionGate(IServiceCollection services)
    {
        var gate = services.LastOrDefault(s => !s.IsKeyedService && s.ServiceType == typeof(IOutboxRelayGate));
        if (gate is null)
        {
            return; // No relay yet: WebHookAuthorityStartup refuses a relay registered after this point.
        }
        services.AddScoped<IOutboxRelayGate>(sp =>
        {
            sp.GetRequiredService<WebHookGateProbe>().Wrapped = true;
            return new WebHookAdmissionGate(sp.GetRequiredService<WebHookDeliverySelection>(), Inner(sp, gate));
        });
    }

    private static IOutboxRelayGate Inner(IServiceProvider sp, ServiceDescriptor gate) => (IOutboxRelayGate)(
        gate.ImplementationInstance
        ?? gate.ImplementationFactory?.Invoke(sp)
        ?? ActivatorUtilities.CreateInstance(sp, gate.ImplementationType!));

    private static OutboxJobSubscription Subscription(string type, WebHookDeliverySelection selection) => new()
    {
        EventType = type,
        SourceAssembly = typeof(SelectedWebHookSubscriber).Assembly,
        JobType = selection.Sender == WebHookSender.Rows ? "PlanWebHookDeliveries" : WebHookDeliveryPayload.JobType,
        Requests = static (sp, delivery, ct) => sp.GetRequiredService<SelectedWebHookSubscriber>().RequestsAsync(delivery, ct)
    };
}

internal sealed class WebHookGateProbe
{
    internal bool Wrapped { get; set; }
}

internal sealed class WebHookAdmissionGate(WebHookDeliverySelection selection, IOutboxRelayGate relay) : IOutboxRelayGate
{
    /// <summary>Refuses a host whose outbox relay would claim webhook events without the sender selection.</summary>
    /// <remarks>Other decorators may wrap this gate; building the chain marks the scope's probe when it is inside.</remarks>
    internal static void EnsureGated(IServiceProvider services)
    {
        if (services.GetService<IOutboxRelayGate>() is not null && !services.GetRequiredService<WebHookGateProbe>().Wrapped)
        {
            throw new InvalidOperationException(
                "The outbox relay is not gated by webhook sender selection. Register persistence (the outbox relay) before webhook processing.");
        }
    }

    public Task<bool> IsRelayEnabledAsync(CancellationToken cancellationToken) =>
        selection.Sender is WebHookSender.Rows or WebHookSender.Legacy
            ? relay.IsRelayEnabledAsync(cancellationToken) : Task.FromResult(false);
}

internal sealed class SelectedWebHookSubscriber(IServiceProvider services, WebHookDeliverySelection selection) : IOutboxIntegrationEventHandler
{
    public IReadOnlyCollection<string> EventTypes => WebHookEvents.EventTypes;

    public Task HandleAsync(IOutboxMessage message, CancellationToken cancellationToken) => selection.Sender switch
    {
        WebHookSender.Rows => services.GetRequiredService<IRowWebHookChannel>().PlanAsync(message, cancellationToken),
        WebHookSender.Legacy => services.GetRequiredService<WebHookOutboxIntegrationEventHandler>().HandleAsync(message, cancellationToken),
        _ => throw new InvalidOperationException("Webhook processing is paused.")
    };

    internal async Task<IReadOnlyList<BackgroundJobRequest>> RequestsAsync(OutboxDelivery delivery, CancellationToken ct)
    {
        if (selection.Sender == WebHookSender.Rows)
        {
            return [services.GetRequiredService<IRowWebHookChannel>().PlanningJob(delivery.Message, delivery.Scope)];
        }
        if (selection.Sender != WebHookSender.Legacy)
        {
            throw new InvalidOperationException("Webhook processing is paused.");
        }
        var subscribers = await services.GetRequiredService<WebHookEndpointExpander>().ExpandAsync(delivery.Message, delivery.Message.TenantId, ct);
        return subscribers.Select(s => BackgroundJobRequest.Create(s.Payload, delivery.Scope,
            dedupKey: OutboxSubscriptionServiceCollectionExtensions.DedupKeyFor(delivery.Message, s.SubscriberKey))).ToArray();
    }
}

internal sealed class SelectedWebHookJob(IServiceProvider services, WebHookDeliverySelection selection) : IBackgroundJobHandler
{
    private static readonly TimeSpan _notSelectedDelay = TimeSpan.FromMinutes(1);

    public string JobType => WebHookDeliveryPayload.JobType;
    public Task<JobOutcome> ExecuteAsync(BackgroundJobContext job, CancellationToken cancellationToken) => selection.Sender switch
    {
        WebHookSender.Legacy => services.GetRequiredService<WebHookDeliveryJobHandler>().ExecuteAsync(job, cancellationToken),
        WebHookSender.Rows => services.GetRequiredService<IRowWebHookChannel>().ConvertAsync(job, cancellationToken),
        // Not selected yet, or paused: keep the job and its attempt for the node that can run it.
        _ => Task.FromResult<JobOutcome>(new JobOutcome.Defer(DateTimeOffset.UtcNow.Add(_notSelectedDelay)))
    };
}
