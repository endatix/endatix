namespace Endatix.Infrastructure.Identity.Authorization;

/// <summary>
/// What an access cache key carries for one request: the deployment prefix, the system version, and the version of
/// the request's tenant (for a principal without a tenant, the version every change moves).
/// </summary>
/// <param name="Deployment">Random per database and never changed, so two deployments sharing one cache never share a key.</param>
/// <param name="System">The version of system roles.</param>
/// <param name="Scope">The tenant's version, or <see cref="AccessVersion.ANY_TENANT_ID"/>'s for a principal without a tenant.</param>
/// <param name="Actor">For a session an actor runs in another tenant, the version of the actor's own tenant.</param>
internal readonly record struct AccessVersionKey(Guid Deployment, Guid System, Guid Scope, Guid Actor = default)
{
    /// <summary>The key prefix: the deployment.</summary>
    public string Prefix => Deployment.ToString("N");

    /// <summary>The versions, as one key segment.</summary>
    public string Versions => Actor == Guid.Empty ? $"{System:N}{Scope:N}" : $"{System:N}{Scope:N}{Actor:N}";
}
