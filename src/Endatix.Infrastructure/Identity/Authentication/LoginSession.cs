using System.Security.Cryptography;
using System.Text;
using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.Identity;

namespace Endatix.Infrastructure.Identity.Authentication;

internal sealed class LoginSession
{
    public Guid Id { get; private init; }
    public Guid ContextId { get; private set; }
    public required string ClientId { get; init; }
    public long UserId { get; private init; }
    public long HomeTenantId { get; private init; }
    public long TenantId { get; private set; }
    public long? ActorUserId { get; init; }
    public required byte[] RefreshHash { get; set; }
    public ReviewedSessionGrant? ReviewedGrant { get; private set; }
    public DateTime ExpiresAt { get; private set; }
    public DateTime CreatedAt { get; private init; }
    public DateTime LastUsedAt { get; private set; }
    public DateTime? RevokedAt { get; init; }

    internal static LoginSession Start(AppUser user, LoginSessionBinding binding, TokenDto refresh)
    {
        var now = DateTime.UtcNow;
        return new LoginSession
        {
            Id = binding.SessionId,
            ContextId = binding.ContextId,
            ClientId = binding.ClientId,
            UserId = user.Id,
            HomeTenantId = user.TenantId,
            TenantId = user.TenantId,
            RefreshHash = Digest(refresh.Token),
            ExpiresAt = refresh.ExpireAt,
            CreatedAt = now,
            LastUsedAt = now
        };
    }

    internal void BindReviewedGrant(string approved, string renewal)
    {
        ReviewedGrant = new(Id, approved);
        RefreshHash = Digest(renewal, approved);
    }

    internal static byte[] Digest(string token, string? reviewed = null) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(reviewed is null ? token : $"endatix-reviewed-v1\0{reviewed}\0{token}"));
}

// No row for a native/legacy session. An empty string is a product-aware empty grant.
internal sealed record ReviewedSessionGrant(Guid SessionId, string ApprovedScopeText);
