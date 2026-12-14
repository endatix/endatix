namespace Endatix.Infrastructure.Identity.Provisioning;

/// <summary>
/// Reads whether an administrator has locked the stored user of an external identity, for the requests that are
/// authorized without provisioning one.
/// </summary>
internal interface IExternalAccountLock
{
    /// <summary>
    /// True when a user with this external identity is stored at <paramref name="tenantId"/> and an administrator has
    /// locked it (<see cref="AccountLock.IsDeactivated"/>); false when none is stored or it is not locked.
    /// </summary>
    Task<bool> IsDeactivatedAsync(long tenantId, string authProvider, string externalSubjectId, CancellationToken cancellationToken);
}
