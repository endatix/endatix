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
/// Every outbox subscription registered on this host. The job-queue publisher reads it, and the broker publisher through
/// <see cref="OutboxSubscriberQueues"/>; the Jobs module has its own registry, of job types to handlers.
/// </summary>
public sealed class OutboxSubscriptions(IEnumerable<OutboxJobSubscription> subscriptions)
{
    private readonly ILookup<string, OutboxJobSubscription> _byEventType =
        subscriptions.ToLookup(subscription => subscription.EventType, StringComparer.Ordinal);

    /// <summary>Every subscription, grouped by event type.</summary>
    internal IEnumerable<OutboxJobSubscription> All => _byEventType.SelectMany(group => group);

    /// <summary>The subscriptions to <paramref name="eventType"/>, in registration order.</summary>
    public IReadOnlyList<OutboxJobSubscription> For(string eventType) => [.. _byEventType[eventType]];
}
