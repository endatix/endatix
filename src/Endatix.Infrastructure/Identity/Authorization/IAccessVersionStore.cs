namespace Endatix.Infrastructure.Identity.Authorization;

/// <summary>
/// Reads and changes <see cref="AccessVersion"/> values: the cache reads the versions a request keys on, and the commit
/// hook changes the versions of the tenants a transaction touched. The database store is the only one for now; a
/// distributed-cache store can replace it behind this interface.
/// </summary>
internal interface IAccessVersionStore
{
    /// <summary>
    /// Reads, uncached, the deployment prefix and the versions a request in <paramref name="tenantId"/> keys on, in one
    /// query. A missing row reads <see cref="AccessVersion.Initial"/>; <paramref name="tenantId"/> <c>&lt;= 0</c> reads
    /// <see cref="AccessVersion.ANY_TENANT_ID"/>. With <paramref name="actorUserId"/> (a session the actor runs in
    /// another tenant), it also reads the actor's own tenant row, so the actor's account change reaches that session.
    /// </summary>
    Task<AccessVersionKey> ReadAsync(long tenantId, CancellationToken cancellationToken, long? actorUserId = null);

    /// <summary>
    /// Writes a new random version for each row in <paramref name="tenantIds"/> (a tenant through
    /// <see cref="AccessVersion.RowFor"/>, or <see cref="AccessVersion.ANY_TENANT_ID"/> as given), in ascending order,
    /// inserting rows that are missing. The caller names <see cref="AccessVersion.ANY_TENANT_ID"/> when the change
    /// reaches principals without a tenant.
    /// </summary>
    void Change(IReadOnlyCollection<long> tenantIds);

    /// <inheritdoc cref="Change"/>
    Task ChangeAsync(IReadOnlyCollection<long> tenantIds, CancellationToken cancellationToken);
}
