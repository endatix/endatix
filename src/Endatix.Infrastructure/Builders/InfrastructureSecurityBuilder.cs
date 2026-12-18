using System.IdentityModel.Tokens.Jwt;
using Ardalis.GuardClauses;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure;
using Endatix.Infrastructure.Features.Submitters;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Endatix.Infrastructure.Identity.Authorization;
using Endatix.Infrastructure.Identity.Authorization.Data;
using Endatix.Infrastructure.Identity.Authorization.Handlers;
using Endatix.Infrastructure.Identity.Authorization.Strategies;
using Endatix.Infrastructure.Identity.DataProtection;
using Endatix.Infrastructure.Identity.Provisioning;
using Endatix.Infrastructure.Identity.Services;
using Endatix.Infrastructure.Identity.SigningKeys;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Builders;

/// <summary>
/// Builder for configuring Endatix security infrastructure.
/// </summary>
public class InfrastructureSecurityBuilder
{
    /// <summary>
    /// The name of the multi-JWT scheme used tp support multiple JWT based authentication providers
    /// </summary>
    public static readonly string MULTI_JWT_SCHEME_NAME = "MultiJwt";
    private readonly InfrastructureBuilder _parentBuilder;
    private readonly ILogger _logger;
    internal readonly AuthProviderRegistry _authProviderRegistry;
    private AuthenticationBuilder? _authenticationBuilder;
    private bool _signInOff;

    /// <summary>
    /// Initializes a new instance of the InfrastructureSecurityBuilder class.
    /// </summary>
    /// <param name="parentBuilder">The parent infrastructure builder.</param>
    public InfrastructureSecurityBuilder(InfrastructureBuilder parentBuilder)
    {
        _parentBuilder = parentBuilder;
        _logger = parentBuilder.LoggerFactory.CreateLogger<InfrastructureSecurityBuilder>();
        _authProviderRegistry = new AuthProviderRegistry();
    }

    internal IServiceCollection Services => _parentBuilder.Services;
    internal IConfiguration Configuration => _parentBuilder.Configuration;

    /// <summary>
    /// Configures authentication infrastructure with default settings.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public InfrastructureSecurityBuilder UseDefaults()
    {
        LogSetupInfo("Configuring security infrastructure with default settings");

        SigningKeyValidation.ResolveSigningKeys(
            Configuration,
            _parentBuilder.AppEnvironment?.IsDevelopment() == true,
            _logger);
        Services.AddEndatixSecurityServices(Configuration);

        ConfigureIdentity();
        AddEndatixAuthProviders();

        // ASP.NET Core security
        ConfigureAspNetCoreAuthentication();
        AddDefaultAuthorization();

        return this;
    }

    /// <summary>
    /// Configures the security services of a host that signs in no one, such as one that only runs background jobs:
    /// identity, data protection, the account emails and authorization, as <see cref="UseDefaults"/> does, but no
    /// authentication scheme and no signing key, so the host starts without either signing key configured.
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    internal InfrastructureSecurityBuilder UseDefaultsWithoutSignIn()
    {
        LogSetupInfo("Configuring security infrastructure without sign-in");

        _signInOff = true;
        Services.AddEndatixSecurityServicesWithoutSigningKeys(Configuration);
        ConfigureIdentity();
        AddDefaultAuthorization();

        return this;
    }

    /// <summary>
    /// Configure authentication with custom settings.
    /// </summary>
    /// <param name="configure">Action to configure AuthOptions using fluent builder pattern.</param>
    /// <returns>The builder for chaining.</returns>
    public InfrastructureSecurityBuilder ConfigureAuthOptions(Action<AuthOptions> configure)
    {
        LogSetupInfo("Configuring authentication options");
        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Configures submitter claim extraction options.
    /// </summary>
    /// <param name="configure">Action to configure submitter options.</param>
    /// <returns>The builder for chaining.</returns>
    public InfrastructureSecurityBuilder ConfigureSubmitters(Action<SubmitterOptions> configure)
    {
        Guard.Against.Null(configure);

        LogSetupInfo("Configuring submitter options");
        Services.Configure(configure);

        return this;
    }

    /// <summary>
    /// Add Endatix JWT provider (required for token issuance).
    /// </summary>
    /// <returns>The builder for chaining.</returns>
    public InfrastructureSecurityBuilder AddEndatixAuthProviders()
    {
        _authProviderRegistry.RegisterProvider<EndatixJwtOptions>(new EndatixUserJwtAuthProvider(), Services, Configuration);
        _authProviderRegistry.RegisterProvider<EndatixJwtOptions>(new EndatixResourceJwtAuthProvider(), Services, Configuration);

        return this;
    }

    /// <summary>
    /// Add Keycloak provider
    /// </summary>
    public InfrastructureSecurityBuilder AddKeycloakAuthProvider()
    {
        _authProviderRegistry.RegisterProvider<KeycloakOptions>(new KeycloakAuthProvider(), Services, Configuration);
        RegisterKeycloakAuthorizationServices();

        return this;
    }

    /// <summary>
    /// Add Google OAuth provider
    /// </summary>
    public InfrastructureSecurityBuilder AddGoogleAuthProvider()
    {
        _authProviderRegistry.RegisterProvider<GoogleOptions>(new GoogleAuthProvider(), Services, Configuration);

        return this;
    }

    /// <summary>
    /// Registers shared services for external IdP Hub AppUser authorization:
    /// role mapping, profile lookup, and JIT AppUser provisioning.
    /// Call from external auth provider setup when registering an <see cref="IAuthorizationStrategy"/>
    /// that provisions Hub AppUsers from an external identity provider.
    /// </summary>
    public InfrastructureSecurityBuilder AddExternalAppUserAuthorizationServices()
    {
        LogSetupInfo("Adding external AppUser authorization services");
        Services.TryAddSingleton<IDateTimeProvider, DateTimeProvider>();
        Services.TryAddScoped<IExternalAuthorizationMapper, DefaultAuthorizationMapper>();
        Services.TryAddScoped<IExternalAppUserProfileReader, ExternalAppUserProfileReader>();
        Services.TryAddScoped<IExternalAppUserProvisioner, ExternalAppUserProvisioner>();
        Services.TryAddScoped<IPlatformAdminLocalApprovalGate, PlatformAdminLocalApprovalGate>();
        Services.TryAddScoped<IExternalAccountLock, ExternalAccountLock>();

        return this;
    }


    /// <summary>
    /// Add a custom authentication provider.
    /// </summary>
    /// <typeparam name="TConfig">The configuration type for the provider.</typeparam>
    /// <param name="provider">The custom authentication provider.</param>
    /// <returns>The builder for chaining.</returns>
    public InfrastructureSecurityBuilder AddAuthProvider<TConfig>(IAuthProvider provider)
        where TConfig : AuthProviderOptions, new()
    {
        LogSetupInfo($"Adding custom provider: {provider.GetType().Name}");
        _authProviderRegistry.RegisterProvider<TConfig>(provider, Services, Configuration);

        return this;
    }


    /// <summary>
    /// Configures identity with custom settings.
    /// </summary>
    /// <param name="options">The identity configuration options.</param>
    /// <returns>The builder for chaining.</returns>
    public InfrastructureSecurityBuilder ConfigureIdentity(Identity.ConfigurationOptions? options = null)
    {
        LogSetupInfo("Configuring identity");
        options ??= new Identity.ConfigurationOptions();
        Services.AddIdentityConfiguration(options);
        Services.AddEndatixDataProtection(Configuration);

        return this;
    }

    /// <summary>
    /// Builds and returns the parent infrastructure builder.
    /// </summary>
    /// <returns>The parent infrastructure builder.</returns>
    public InfrastructureBuilder Build()
    {
        Services.AddSingleton(_authProviderRegistry);
        if (_signInOff)
        {
            EnsureNoAuthProviderIsRequested();
        }
        else
        {
            EnsureEndatixJwtAuthProviderIsEnabled();
            ConfigureEnabledAuthProviders();
        }

        // Register the scheme selector - based of number of providers, we can also add different implementations for this interface
        Services.AddScoped<IAuthSchemeSelector, DefaultAuthSchemeSelector>();

        LogSetupInfo("Authentication configuration completed");

        return _parentBuilder;
    }

    /// <summary>
    /// Gets the configured provider registry (for internal use).
    /// </summary>
    public AuthProviderRegistry GetRegistry() => _authProviderRegistry;

    private void ConfigureAspNetCoreAuthentication()
    {
        LogSetupInfo("Configuring ASP.NET Core authentication");
        var authOptions = Configuration.GetSection(AuthOptions.SECTION_NAME)
               .Get<AuthOptions>() ?? new AuthOptions();

        _authenticationBuilder = Services.AddAuthentication(options =>
       {
           options.DefaultScheme = authOptions.DefaultScheme;
       });

        // Multi-JWT policy scheme
        _authenticationBuilder.AddPolicyScheme(MULTI_JWT_SCHEME_NAME, "Multi JWT Scheme", options =>
       {
           options.ForwardDefaultSelector = context =>
           {
               var authHeader = context.Request.Headers["Authorization"].FirstOrDefault();
               if (authHeader?.StartsWith("Bearer ") == true)
               {
                   var rawToken = authHeader["Bearer ".Length..].Trim();

                   var authSchemeSelector = context.RequestServices.GetService<IAuthSchemeSelector>();
                   if (authSchemeSelector != null)
                   {
                       var selectedScheme = authSchemeSelector.SelectScheme(rawToken);
                       return selectedScheme;
                   }
               }

               return AuthSchemes.EndatixJwt;
           };
       });
    }

    /// <summary>Registers the policies, the authorization cache with its access version reader, and the permission handlers.</summary>
    private void AddDefaultAuthorization()
    {
        LogSetupInfo("Adding default authorization policies");

        Services.AddAuthorization(options =>
        {
            var defaultPolicy = new AuthorizationPolicyBuilder(MULTI_JWT_SCHEME_NAME)
                .RequireAuthenticatedUser()
                .RequireClaim(JwtRegisteredClaimNames.Sub)
                .Build();
            options.DefaultPolicy = defaultPolicy;

            options.AddPolicy(AuthorizationPolicies.PublicResourceAccess, policy =>
            {
                policy.AddAuthenticationSchemes(AuthSchemes.EndatixReBac);
                policy.RequireAuthenticatedUser();
            });

            options.AddPolicy("TenantAdmin", policy =>
                policy.Requirements.Add(new TenantAdminRequirement()));

            options.AddPolicy("PlatformAdmin", policy =>
                policy.Requirements.Add(new PlatformAdminRequirement()));
        });

        // Register core authorization services
        Services.AddScoped<IClaimsTransformation, ClaimsTransformer>();
        Services.AddSingleton<IAuthorizationMiddlewareResultHandler, RefusedSessionResultHandler>();
        Services.AddScoped<IAccessVersionStore, DatabaseAccessVersionStore>();
        Services.AddScoped<IAuthorizationCache, AuthorizationCache>();
        Services.AddScoped<ICurrentUserAuthorizationService, CurrentUserAuthorizationService>();
        Services.AddScoped<IAuthorizationDataProvider, DefaultAuthorizationDataProvider>();
        Services.AddScoped<IAuthorizationStrategy, DefaultAuthorization>();

        // Register authorization handlers
        Services.AddScoped<IAuthorizationHandler, TenantAdminHandler>();
        Services.AddScoped<IAuthorizationHandler, PlatformAdminHandler>();
        Services.AddScoped<IAuthorizationHandler, AssertionPermissionsHandler>();
    }

    private void RegisterKeycloakAuthorizationServices()
    {
        AddExternalAppUserAuthorizationServices();
        Services.AddScoped<IAuthorizationStrategy, KeycloakTokenIntrospectionAuthorization>();
        Services.AddScoped<ISessionTenant, KeycloakSessionTenant>();
        Services.AddScoped<IKeycloakTokenIntrospectionService, KeycloakTokenIntrospectionService>();
        Services.AddScoped<IKeycloakUserInfoProfileService, KeycloakUserInfoProfileService>();
        Services.AddScoped<KeycloakExternalIdentityProfileResolver>();
    }

    private void ConfigureEnabledAuthProviders()
    {
        Guard.Against.Null(_authenticationBuilder, message: "AuthenticationBuilder is not configured. Call ConfigureAspNetCoreAuthentication() first.");

        var isDevelopment = _parentBuilder.AppEnvironment?.IsDevelopment() ?? false;

        foreach (var registration in _authProviderRegistry.GetRequestedRegistrations())
        {
            var configSection = Configuration.GetSection(registration.ConfigurationSectionPath);
            var config = configSection.Get(registration.ConfigType) as AuthProviderOptions;

            if (config?.Enabled is not true)
            {
                continue;
            }

            var isConfigured = registration.Provider.Configure(_authenticationBuilder, configSection, isDevelopment);
            if (isConfigured)
            {
                _authProviderRegistry.AddActiveProvider(registration.Provider);
                LogSetupInfo($"Configured {registration.Provider.SchemeName} auth provider");
            }
        }
    }

    // A provider added after UseDefaultsWithoutSignIn() would never be configured, so its sign-ins would fail with no clue why.
    private void EnsureNoAuthProviderIsRequested()
    {
        if (_authProviderRegistry.GetRequestedRegistrations().Any())
        {
            throw new InvalidOperationException(
                $"An authentication provider was added to a host configured with {nameof(UseDefaultsWithoutSignIn)}(), which signs in no one. " +
                "Remove the provider, or configure security with UseDefaults().");
        }
    }

    /// <summary>
    /// Ensures that the EndatixJwt provider is enabled in configuration.
    /// This provider is required for token issuance and must be enabled.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when EndatixJwt provider is disabled.</exception>
    private void EnsureEndatixJwtAuthProviderIsEnabled()
    {
        var registrations = _authProviderRegistry.GetRequestedRegistrations().ToList();

        var userRegistration = registrations.FirstOrDefault(reg => reg.Provider.SchemeName == AuthSchemes.EndatixJwt) ??
            throw new InvalidOperationException(
                "EndatixJwt provider is required. Call AddEndatixAuthProviders() in your authentication configuration.");

        _ = registrations.FirstOrDefault(reg => reg.Provider.SchemeName == AuthSchemes.EndatixReBac) ??
            throw new InvalidOperationException(
                "EndatixReBac provider is required. Call AddEndatixAuthProviders() in your authentication configuration.");

        var configSection = Configuration.GetSection(userRegistration.ConfigurationSectionPath);

        if (configSection.Get(userRegistration.ConfigType) is not AuthProviderOptions config || !config.Enabled)
        {
            throw new InvalidOperationException(
                $"EndatixJwt provider is required and must be enabled. " +
                $"Please set 'Endatix:Auth:Providers:EndatixJwt:Enabled' to 'true' in your configuration. " +
                $"This provider is required for issuing Endatix JWT tokens and authentication.");
        }
    }

    /// <summary>
    /// Logs setup information with a consistent prefix.
    /// </summary>
    /// <param name="message">The message to log.</param>
    private void LogSetupInfo(string message)
    {
        _logger.LogDebug("[🔐 Security Setup] {Message}", message);
    }
}
