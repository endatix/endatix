using Endatix.Infrastructure.Identity.Authentication.Interactions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenIddict.Validation.AspNetCore;

namespace Endatix.Infrastructure.Identity.Authentication.Providers;

internal sealed class OAuthIssuerOptions : AuthProviderOptions
{
    public ConsentOptions? Consent { get; set; }
    public string Issuer { get; set; } = "";
    public string Resource { get; set; } = "";
    public string SigningCertificatePath { get; set; } = "";
    public string EncryptionCertificatePath { get; set; } = "";
    public string[] VerificationCertificatePaths { get; set; } = [];
    public string[] RetiredEncryptionCertificatePaths { get; set; } = [];
}

internal sealed class OAuthIssuerProvider(AuthProviderRegistry registry) : IAuthProvider
{
    private const string SECTION = "Endatix:Auth:Providers:EndatixOAuth";
    private Uri? _issuer;

    public string SchemeName => OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
    public string ConfigurationSectionPath => SECTION;

    internal static void Register(AuthProviderRegistry registry, IServiceCollection services, IConfiguration configuration)
    {
        if (configuration.GetValue<bool>($"{SECTION}:Enabled"))
        {
            registry.RegisterProvider<OAuthIssuerOptions>(new OAuthIssuerProvider(registry), services, configuration);
        }
    }

    public bool CanHandle(string issuer, string rawToken) =>
        _issuer is not null && string.Equals(issuer, _issuer.AbsoluteUri, StringComparison.Ordinal);

    public bool Configure(AuthenticationBuilder builder, IConfigurationSection providerConfig, bool isDevelopment = false)
    {
        var options = providerConfig.Get<OAuthIssuerOptions>()!;
        _issuer = ReadHttpsUri(options.Issuer, "issuer");
        if (registry.SelectScheme(_issuer.AbsoluteUri, "") is not null ||
            registry.SelectScheme(_issuer.AbsoluteUri.TrimEnd('/'), "") is not null)
        {
            throw new InvalidOperationException("The OAuth issuer conflicts with another active authentication provider.");
        }

        var resource = ReadHttpsUri(options.Resource, "resource");
        new OAuthIssuerRegistration(_issuer, resource).Configure(builder.Services, options);
        return true;
    }

    private static Uri ReadHttpsUri(string value, string name)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
        {
            throw new InvalidOperationException($"The OAuth {name} must be an absolute HTTPS URI without user info, query or fragment.");
        }
        return uri;
    }
}
