namespace Endatix.Core.Abstractions;

/// <summary>
/// Options for minting an access token. See ARCHITECTURE.md (JWT session).
/// TenantId is always the session tid. SessionStamp comes from <see cref="IAccountGate"/>.
/// ActorUserId set → act claim (assume-tenant).
/// </summary>
public sealed record AccessTokenIssueOptions(
    long TenantId,
    string SessionStamp,
    long? ActorUserId = null,
    int? AccessExpiryMinutes = null,
    string? Audience = null);
