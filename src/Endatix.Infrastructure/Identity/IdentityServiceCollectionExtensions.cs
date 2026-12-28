using System.IdentityModel.Tokens.Jwt;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Account;
using Endatix.Core.Abstractions.Authorization.PublicForm;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Abstractions.Submissions;
using Endatix.Core.Authorization.Access;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Features.Auth;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Framework.Configuration;
using Endatix.Infrastructure.Caching;
using Endatix.Infrastructure.Features.AccessControl;
using Endatix.Infrastructure.Features.Account;
using Endatix.Infrastructure.Features.Account.Emails;
using Endatix.Infrastructure.Features.Authorization.PublicForm;
using Endatix.Infrastructure.Features.Outbox;
using Endatix.Infrastructure.Features.PlatformAdmin;
using Endatix.Infrastructure.Features.Submissions;
using Endatix.Infrastructure.Features.Submitters;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.EmailVerification;
using Endatix.Infrastructure.Identity.HubGuides;
using Endatix.Infrastructure.Identity.Repositories;
using Endatix.Infrastructure.Identity.Services;
using Endatix.Infrastructure.Identity.SigningKeys;
using Endatix.Infrastructure.Identity.Users;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Identity;

/// <summary>
/// Extension methods for configuring identity services in the dependency injection container.
/// </summary>
public static class IdentityServiceCollectionExtensions
{
    private const int DEFAULT_PASSWORD_RESET_TOKEN_EXPIRATION_IN_MINUTES = 120;
    private const int MAX_FAILED_SIGN_IN_ATTEMPTS = 5;
    private const int SIGN_IN_LOCK_IN_MINUTES = 15;

    /// <summary>
    /// Adds identity configuration with custom options to the service collection.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="options">The custom configuration options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddIdentityConfiguration(this IServiceCollection services, ConfigurationOptions options)
    {
        services.AddIdentityCore<AppUser>(identityOptions =>
                {
                    identityOptions.ClaimsIdentity.UserIdClaimType = JwtRegisteredClaimNames.Sub;
                    identityOptions.Lockout.MaxFailedAccessAttempts = MAX_FAILED_SIGN_IN_ATTEMPTS;
                    identityOptions.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(SIGN_IN_LOCK_IN_MINUTES);
                    identityOptions.Lockout.AllowedForNewUsers = true;
                })
                .AddRoles<AppRole>()
                .AddUserValidator<ExternalAppUserValidator>()
                .AddEntityFrameworkStores<AppIdentityDbContext>()
                .AddDefaultTokenProviders();

        services.Configure<DataProtectionTokenProviderOptions>(options =>
        {
            options.TokenLifespan = TimeSpan.FromMinutes(DEFAULT_PASSWORD_RESET_TOKEN_EXPIRATION_IN_MINUTES);
        });

        if (options.InitialUserSettings != null)
        {
            services.Configure<InitialUserOptions>(config =>
            {
                config.Email = options.InitialUserSettings.Email;
                config.Password = options.InitialUserSettings.Password;
            });
        }

        return services;
    }

    /// <summary>
    /// Adds all Endatix security infrastructure services (identity, authentication, JWT, authorization).
    /// This replaces AddEndatixIdentityEssentialServices and AddEndatixJwtServices.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddEndatixSecurityServices(this IServiceCollection services, IConfiguration configuration) =>
        services.AddSecurityServices(configuration).AddSigningKeyOptions(configuration);

    /// <summary>
    /// Adds the security services a host that signs and checks no token needs, such as one that only runs background
    /// jobs: the same services as <see cref="AddEndatixSecurityServices"/>, without the startup rule on the signing keys.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration.</param>
    /// <returns>The service collection for chaining.</returns>
    internal static IServiceCollection AddEndatixSecurityServicesWithoutSigningKeys(this IServiceCollection services, IConfiguration configuration) =>
        services.AddSecurityServices(configuration).AddSubmissionTokenOptions(configuration);

    private static IServiceCollection AddSecurityServices(this IServiceCollection services, IConfiguration configuration)
    {
        // Register essential identity services
        services.AddScoped<IAuthService, AuthService>();
        services.AddScoped<ISignInAttempts, SignInAttempts>();
        services.AddScoped<IAccountGate, AccountGate>();
        services.AddScoped<IUserService, AppUserService>();
        services.AddScoped<IUserContext, UserContext>();
        services.AddScoped<IActorAccessor, ActorAccessor>();
        services.AddScoped<IHubGuide, HubGuideService>();
        services.AddScoped<FirstStepsReader>();
        services.AddSubmitterResolution(configuration);

        // Register security related domain services
        services.AddScoped<IUserRegistrationService, AppUserRegistrationService>();
        services.AddScoped<IEmailVerificationService, EmailVerificationService>();
        services.AddScoped<IUserPasswordManageService, UserPasswordManageService>();
        services.AddScoped<IAccountEmailRequests, AddressedAccountEmailRequests>();
        services.AddAppLevelOutboxWork<PasswordResetEmailOutboxWork>();
        services.AddAppLevelOutboxWork<VerificationEmailOutboxWork>();
        services.AddAccountEmails();
        services.AddHostedService<IdentityAppDatabaseStartupCheck>();
        services.AddScoped<IUserTokenService, JwtTokenService>();
        services.AddScoped<IRepository<EmailVerificationToken>, EmailVerificationTokenRepository>();
        services.AddScoped<RoleManagementService>();
        services.AddScoped<IRoleManagementService>(sp => sp.GetRequiredService<RoleManagementService>());
        services.AddScoped<ISystemRoleAssignment>(sp => sp.GetRequiredService<RoleManagementService>());

        // Register Identity repositories
        services.AddScoped<IRolesRepository, RolesRepository>();

        // Register Identity Unit of Work for identity operations
        services.AddKeyedScoped<IUnitOfWork, IdentityUnitOfWork>("identity");

        // Register submission access token service
        services.AddScoped<ISubmissionAccessTokenService, SubmissionAccessTokenService>();
        services.AddScoped<ISubmissionTokenService, SubmissionTokenService>();
        services.AddScoped<IFormAccessTokenService, FormAccessTokenService>();

        services.AddScoped<StartedVersionReader>().AddScoped<FormRuntimeScopeReader>().AddScoped<IFormRuntimeScopeReader, FormAccessRoutingReader>();
        services.AddScoped<IClosedFormAccess, ClosedFormAccess>();
        services.AddScoped<PrivateFormTokens>();
        services.AddScoped<PublicFormAccessPolicy>();
        services.AddScoped<IResourceAccessQuery<PublicFormAccessData, PublicFormAccessContext>>(sp => sp.GetRequiredService<PublicFormAccessPolicy>());

        services.AddScoped<SubmissionAccessPolicy>();
        services.AddScoped<IResourceAccessQuery<SubmissionAccessData, SubmissionAccessContext>>(sp => sp.GetRequiredService<SubmissionAccessPolicy>());

        services.AddScoped<FormAccessPolicy>();
        services.AddScoped<IResourceAccessQuery<FormAccessData, FormAccessContext>>(sp => sp.GetRequiredService<FormAccessPolicy>());

        services.AddScoped<FormTemplateAccessPolicy>();
        services.AddScoped<IResourceAccessQuery<FormTemplateAccessData, FormTemplateAccessContext>>(sp => sp.GetRequiredService<FormTemplateAccessPolicy>());

        services.AddScoped<IFormAccessCacheInvalidator, FormAccessCacheInvalidator>();
        services.AddPlatformAdminFeatures();
        services.AddScoped<IAuthSettingsReader, AuthSettingsReader>();

        // Register email verification options
        services.AddOptions<EmailVerificationOptions>()
            .BindConfiguration(EndatixOptionsBase.GetSectionName<EmailVerificationOptions>())
            .ValidateDataAnnotations()
            .ValidateOnStart();

        // Register Auth Options
        services.AddOptions<AuthOptions>()
                .BindConfiguration(AuthOptions.SECTION_NAME)
                .ValidateDataAnnotations()
                .ValidateOnStart();

        return services;
    }
}
