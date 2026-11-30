using Microsoft.AspNetCore.Builder;

namespace Endatix.Infrastructure.Identity.Authentication;

/// <summary>Resource-server scope requirements. Registering one here does not allow the issuer to grant it.</summary>
public sealed class OAuthProductScope
{
    private OAuthProductScope(string name) => Name = name;

    internal string Name { get; }
    /// <summary>Read or check form drafts.</summary>
    public static OAuthProductScope ReadForms { get; } = new("forms:read");
    /// <summary>Read owner submission data.</summary>
    public static OAuthProductScope ReadSubmissions { get; } = new("submissions:read");
    /// <summary>Change a submission's status.</summary>
    public static OAuthProductScope WriteSubmissions { get; } = new("submissions:write");
    /// <summary>Read webhook events, configured memberships or history within the caller's current rights.</summary>
    public static OAuthProductScope ReadWebhooks { get; } = new("webhooks:read");
    /// <summary>Send a synthetic event to a configured destination.</summary>
    public static OAuthProductScope TestWebhooks { get; } = new("webhooks:test");
    /// <summary>Change one event membership on its configuration owner.</summary>
    public static OAuthProductScope ManageWebhooks { get; } = new("webhooks:manage");

    /// <summary>Marks this individual route for delegated access, in addition to its ordinary authorization.</summary>
    public void Attach(RouteHandlerBuilder endpoint) => endpoint.WithMetadata(this);
}
