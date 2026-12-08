using Endatix.Core.Infrastructure.Domain;

namespace Endatix.Core.Events;

/// <summary>
/// An administrator locked or unlocked a user in a tenant. Raised on the <c>Tenant</c> aggregate in the same
/// transaction as the lock, so a lock that fails to save leaves no event.
/// </summary>
public abstract class UserLockEvent : DomainEventBase, ITenantScopedEvent
{
    /// <summary>Records that <paramref name="actorUserId"/> locked or unlocked <paramref name="userId"/> in <paramref name="tenantId"/>.</summary>
    protected UserLockEvent(long actorUserId, long userId, long tenantId, DateTime occurredAt)
    {
        ActorUserId = actorUserId;
        UserId = userId;
        TenantId = tenantId;
        OccurredAt = occurredAt;
        DateOccurred = occurredAt;
    }

    /// <summary>The administrator who locked or unlocked the user.</summary>
    public long ActorUserId { get; }

    /// <summary>The user who was locked or unlocked.</summary>
    public long UserId { get; }

    /// <inheritdoc />
    public long TenantId { get; }

    /// <summary>When the lock or unlock was requested, in UTC.</summary>
    public DateTime OccurredAt { get; }

    /// <inheritdoc />
    public abstract string EventType { get; }

    /// <inheritdoc />
    public object GetPayload() => new
    {
        actorUserId = ActorUserId,
        userId = UserId,
        tenantId = TenantId,
        occurredAt = OccurredAt
    };
}

/// <summary>Outbox <c>user.locked_out</c>: an administrator locked a user.</summary>
public sealed class UserLockedOutEvent(long actorUserId, long userId, long tenantId, DateTime occurredAt)
    : UserLockEvent(actorUserId, userId, tenantId, occurredAt)
{
    /// <inheritdoc />
    public override string EventType => "user.locked_out";
}

/// <summary>Outbox <c>user.unlocked</c>: an administrator unlocked a user.</summary>
public sealed class UserUnlockedEvent(long actorUserId, long userId, long tenantId, DateTime occurredAt)
    : UserLockEvent(actorUserId, userId, tenantId, occurredAt)
{
    /// <inheritdoc />
    public override string EventType => "user.unlocked";
}
