using System.Reflection;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Outbox.Engine;

namespace Endatix.Infrastructure.Features.Outbox;

/// <summary>
/// One subscription: an outbox event type bound to the job type that does a module's work for it.
/// </summary>
/// <remarks>
/// Built by <see cref="OutboxSubscriptionServiceCollectionExtensions"/>; a module registers its own, next to its
/// job handlers.
/// </remarks>
public sealed class OutboxJobSubscription
{
    internal OutboxJobSubscription()
    {
    }

    /// <summary>The outbox event type the subscription listens to.</summary>
    public string EventType { get; internal init; } = string.Empty;

    /// <summary>The job type each of its jobs runs as.</summary>
    public string JobType { get; internal init; } = string.Empty;

    /// <summary>The assembly that owns the work, or the payload's when no work owns the subscription.</summary>
    public Assembly SourceAssembly { get; internal init; } = null!;

    /// <summary>The outbox work whose job this is, when the work registered it; otherwise none.</summary>
    internal Type? WorkType { get; init; }

    /// <summary>
    /// Whether this subscription does <paramref name="handler"/>'s work as a job: an outbox work needs its own job,
    /// any other handler one registered from its assembly that no work owns.
    /// </summary>
    internal bool Covers(IOutboxIntegrationEventHandler handler) =>
        IsOutboxWork(handler)
            ? WorkType == handler.GetType()
            : WorkType is null && SourceAssembly == handler.GetType().Assembly;

    internal static bool IsOutboxWork(IOutboxIntegrationEventHandler handler) =>
        handler.GetType().GetInterfaces().Any(candidate =>
            candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IOutboxWork<>));

    /// <summary>Reads the tenant from an app-level message; <see langword="null"/> takes the message's own.</summary>
    internal Func<IOutboxMessage, long>? TenantResolver { private get; init; }

    /// <summary>
    /// Whether the jobs are system jobs: the work belongs to no tenant, so it takes only app-level messages.
    /// </summary>
    internal bool AppLevel { get; init; }

    /// <summary>The owning work's <c>onlyWhen</c>, when it has one.</summary>
    internal Func<IOutboxMessage, bool>? OnlyWhen { private get; init; }

    /// <summary>
    /// Whether the owning work's <c>onlyWhen</c> skips <paramref name="message"/>. Checked before
    /// <see cref="ResolveScope"/>, so a message the work skips never reaches its scope check and cannot block the
    /// message's other subscribers.
    /// </summary>
    internal bool Skips(IOutboxMessage message) => OutboxWorkFilter.Skips(OnlyWhen, message);

    /// <summary>Builds the job requests for a message delivered to one scope.</summary>
    internal OutboxRequestsBuilder Requests { private get; init; } = null!;
    internal Func<IServiceProvider, OutboxDelivery, string, BackgroundJobRequest>? Restore { get; init; }

    /// <summary>
    /// The tenant the jobs belong to: the message's own, or what the subscription's resolver reads from the
    /// message when the message is app-level.
    /// </summary>
    public long ResolveTenantId(IOutboxMessage message) =>
        TenantResolver is null ? message.TenantId : TenantResolver(message);

    /// <summary>
    /// The scope the jobs belong to: the system for an app-level subscription, otherwise the tenant
    /// <see cref="ResolveTenantId"/> reads.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// An app-level subscription got a message that names a tenant, or a tenant subscription resolved no tenant.
    /// Failing the publish retries the message and then fails it, where an operator sees it, instead of writing a job
    /// that runs in the wrong scope.
    /// </exception>
    internal JobScope ResolveScope(IOutboxMessage message)
    {
        if (AppLevel)
        {
            return message.TenantId == OutboxAppLevel.NoTenant
                ? JobScope.System
                : throw new InvalidOperationException(
                    $"Outbox message {message.Id} ({message.EventType}) names a tenant, but subscriber {JobType} runs " +
                    $"system jobs for app-level messages only.");
        }

        var tenantId = ResolveTenantId(message);
        return tenantId > 0
            ? JobScope.ForTenant(tenantId)
            : throw new InvalidOperationException(
                $"Outbox message {message.Id} ({message.EventType}) resolved no tenant for subscriber {JobType}.");
    }

    /// <summary>The job requests for <paramref name="delivery"/>, one per subscriber.</summary>
    internal Task<IReadOnlyList<BackgroundJobRequest>> BuildRequestsAsync(
        IServiceProvider services,
        OutboxDelivery delivery,
        CancellationToken cancellationToken) =>
        Requests(services, delivery, cancellationToken);

    internal Task<IReadOnlyList<BackgroundJobRequest>> PlanAsync(IServiceProvider services, IOutboxMessage message, CancellationToken token) =>
        Skips(message) ? Task.FromResult<IReadOnlyList<BackgroundJobRequest>>([]) :
            BuildRequestsAsync(services, new OutboxDelivery(message, ResolveScope(message)), token);
}

/// <summary>Builds the job requests one subscription makes of a message delivered to one scope.</summary>
internal delegate Task<IReadOnlyList<BackgroundJobRequest>> OutboxRequestsBuilder(
    IServiceProvider services,
    OutboxDelivery delivery,
    CancellationToken cancellationToken);

/// <summary>An outbox message, and the scope whose jobs it becomes.</summary>
internal readonly record struct OutboxDelivery(IOutboxMessage Message, JobScope Scope);

/// <summary>What an app-level outbox row, one written outside any tenant, stores as its tenant.</summary>
internal static class OutboxAppLevel
{
    public const long NoTenant = AuthConstants.DEFAULT_TENANT_ID;
}

/// <summary>
/// Every outbox subscription registered on this host. Only the job-queue publisher reads it; the Jobs module has
/// its own registry, of job types to handlers.
/// </summary>
public sealed class OutboxSubscriptions(IEnumerable<OutboxJobSubscription> subscriptions)
{
    internal IReadOnlyList<OutboxJobSubscription> All { get; } = subscriptions.ToArray();
    private readonly ILookup<string, OutboxJobSubscription> _byEventType =
        subscriptions.ToLookup(subscription => subscription.EventType, StringComparer.Ordinal);

    /// <summary>The subscriptions to <paramref name="eventType"/>, in registration order.</summary>
    public IReadOnlyList<OutboxJobSubscription> For(string eventType) => [.. _byEventType[eventType]];

    /// <summary>
    /// Refuses to deliver to the job queue while any inline handler would lose its events: every event type an
    /// inline handler lists needs a subscription registered from the handler's own assembly, or the relay would
    /// mark the event sent with that module's work never done. A module that is not loaded at all cannot be seen
    /// here; that stays a deployment rule.
    /// </summary>
    public void Validate(IEnumerable<IOutboxIntegrationEventHandler> inlineHandlers)
    {
        var handlers = inlineHandlers.ToList();
        ThrowIfRegisteredTwice(handlers);
        foreach (var handler in handlers)
        {
            ThrowIfJobRunsOnOtherEvents(handler);
            var eventType = handler.EventTypes.FirstOrDefault(type =>
                !_byEventType[type].Any(subscription => subscription.Covers(handler)));
            if (eventType is not null)
            {
                throw new InvalidOperationException(
                    $"The outbox handler {handler.GetType().FullName} handles '{eventType}', but its module registers " +
                    $"no job subscription for it, so with Endatix:Outbox:DeliverToJobQueue on that work would be " +
                    $"marked sent and never done. Register the subscription or turn the switch off.");
            }
        }
    }

    // However it was registered, an inline handler type that resolves twice runs every message twice.
    private static void ThrowIfRegisteredTwice(List<IOutboxIntegrationEventHandler> handlers)
    {
        var twice = handlers.GroupBy(handler => handler.GetType()).FirstOrDefault(group => group.Count() > 1);
        if (twice is not null)
        {
            throw new InvalidOperationException(
                $"The outbox handler {twice.Key.FullName} is registered {twice.Count()} times, so it would run every " +
                $"message that often inline. Register it once.");
        }
    }

    // A work's job subscribes HandledEventTypes, its inline handler runs on EventTypes: they must be the same events.
    private void ThrowIfJobRunsOnOtherEvents(IOutboxIntegrationEventHandler handler)
    {
        var extra = _byEventType.SelectMany(group => group).FirstOrDefault(subscription =>
            subscription.WorkType == handler.GetType() && !handler.EventTypes.Contains(subscription.EventType));
        if (extra is not null)
        {
            throw new InvalidOperationException(
                $"The outbox work {handler.GetType().FullName} runs its job on '{extra.EventType}', which its EventTypes " +
                $"do not list, so inline and job delivery would do different work. Make EventTypes return HandledEventTypes.");
        }
    }
}
