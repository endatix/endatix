namespace Endatix.Core.Abstractions;

/// <summary>
/// Claims read from a validated Endatix access token.
/// </summary>
/// <param name="UserId">The token subject.</param>
/// <param name="TenantId">The session tenant (<c>tid</c>).</param>
/// <param name="ActorUserId">The acting administrator (<c>act</c>) of an assumed session, else null.</param>
/// <param name="SessionStamp">Null for a token issued before sessions carried a stamp.</param>
public sealed record AccessTokenSession(long UserId, long TenantId, long? ActorUserId, string? SessionStamp = null);
