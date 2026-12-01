namespace Endatix.Core.Abstractions;

/// <summary>
/// Claims read from a validated Endatix access token.
/// </summary>
/// <param name="SessionStamp">Null for a token issued before sessions carried a stamp.</param>
public sealed record AccessTokenSession(long UserId, long TenantId, long? ActorUserId, string? SessionStamp = null);
