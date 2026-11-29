namespace Endatix.Core.Abstractions;

/// <summary>
/// Claims read from a validated Endatix access token.
/// </summary>
public sealed record AccessTokenSession(long UserId, long TenantId, long? ActorUserId)
{
    /// <summary>The validated login binding; absent for tokens issued before login sessions.</summary>
    public LoginSessionBinding? Binding { get; init; }
    /// <summary>The issuer validated when the local access token was read.</summary>
    public string? Issuer { get; init; }
    /// <summary>A scoped or delegated bearer requires the issuer's grant check, including explicitly empty scopes.</summary>
    public bool CarriesGrant { get; init; }
}
