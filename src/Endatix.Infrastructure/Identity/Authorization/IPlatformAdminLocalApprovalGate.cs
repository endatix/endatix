namespace Endatix.Infrastructure.Identity.Authorization;

/// <summary>
/// Enforces local PlatformAdmin approval for externally mapped roles.
/// </summary>
internal interface IPlatformAdminLocalApprovalGate
{
    /// <summary>
    /// Returns mapped roles and permissions after applying local PlatformAdmin approval rules.
    /// </summary>
    Task<MappedRoleGrants> ApplyAsync(
        long tenantId,
        string authProvider,
        string externalSubjectId,
        long? userId,
        MappedRoleGrants mapped,
        CancellationToken cancellationToken);
}

/// <summary>
/// Mapped roles and the permissions they grant, with the next time those permissions change (null when none has a
/// deadline): the input of PlatformAdmin local-approval filtering and its result.
/// </summary>
internal sealed record MappedRoleGrants(string[] Roles, string[] Permissions, DateTime? ExpiresAt);
