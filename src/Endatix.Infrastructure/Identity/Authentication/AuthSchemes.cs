namespace Endatix.Infrastructure.Identity.Authentication;

public static class AuthSchemes
{
    public const string EndatixJwt = "EndatixJwt";

    /// <summary>Endpoint metadata permitting delegated identity lookup under the host's authorization policy.</summary>
    public static object OAuthIdentityLookup { get; } = new();

    /// <summary>JWT bearer for ReBAC / form-access tokens (distinct issuer and audience from hub tokens).</summary>
    public const string EndatixReBac = "EndatixReBac";
}
