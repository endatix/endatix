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
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;
using Endatix.Core.UseCases.Identity.AssumeTenant;
using Endatix.Core.UseCases.Identity.ExitAssume;
using Endatix.Framework.Configuration;
using Endatix.Infrastructure.Caching;
using Endatix.Infrastructure.Features.AccessControl;
using Endatix.Infrastructure.Features.Account;
using Endatix.Infrastructure.Features.Authorization.PublicForm;
using Endatix.Infrastructure.Features.PlatformAdmin;
using Endatix.Infrastructure.Features.Submissions;
using Endatix.Infrastructure.Features.Submitters;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.EmailVerification;
using Endatix.Infrastructure.Identity.Repositories;
using Endatix.Infrastructure.Identity.Services;
using Endatix.Infrastructure.Identity.SigningKeys;
using Endatix.Infrastructure.Identity.Users;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Endatix.Infrastructure.Identity;

/// <summary>
/// Extension methods for configuring identity services in the dependency injection container.
/// </summary>
public static class IdentityServiceCollectionExtensions
{
    private const int DEFAULT_PASSWORD_RESET_TOKEN_EXPIRATION_IN_MINUTES = 120;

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
    public static IServiceCollection AddEndatixSecurityServices(this IServiceCollection services, IConfiguration configuration)
    {
        // Register essential identity services
        AddLoginSessions(services);
        services.AddScoped<IUserService, AppUserService>();
        services.AddScoped<IUserContext, UserContext>();
        services.AddScoped<IActorAccessor, ActorAccessor>();
        services.AddSubmitterResolution(configuration);

        // Register security related domain services
        services.AddScoped<IUserRegistrationService, AppUserRegistrationService>();
        services.AddScoped<IEmailVerificationService, EmailVerificationService>();
        services.AddScoped<IUserPasswordManageService, UserPasswordManageService>();
        services.AddScoped<IRepository<EmailVerificationToken>, EmailVerificationTokenRepository>();
        services.AddScoped<RoleManagementService>();
        services.AddScoped<IRoleManagementService>(sp => sp.GetRequiredService<RoleManagementService>());
        services.AddScoped<ISystemRoleAssignment>(sp => sp.GetRequiredService<RoleManagementService>());

        // Register Identity repositories
        services.AddScoped<IRolesRepository, RolesRepository>();

        // Register Identity Unit of Work for identity operations
        services.AddKeyedScoped<IUnitOfWork, IdentityUnitOfWork>("identity");

        // Register submission access token service
        services.AddSigningKeyOptions(configuration);
        services.AddScoped<ISubmissionAccessTokenService, SubmissionAccessTokenService>();
        services.AddScoped<ISubmissionTokenService, SubmissionTokenService>();
        services.AddScoped<IFormAccessTokenService, FormAccessTokenService>();

        services.AddScoped<IFormRuntimeScopeReader, FormRuntimeScopeReader>();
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

    private static void AddLoginSessions(IServiceCollection services)
    {
        services.TryAddScoped<IAuthService, AuthService>();
        services.TryAddScoped<IUserTokenService, JwtTokenService>();
        services.AddScoped<AuthenticatedLogin>();
        services.AddScoped<TransitionSessionWriter>();
        services.AddScoped<ILoginSessionStore, LoginSessionStore>();
        services.TryAddScoped<ILoginSessions, LoginSessions>();
        services.TryAddScoped<ILoginSessionTransactions, LoginSessionTransactions>();
        services.AddScoped<IPipelineBehavior<AssumeTenantCommand, Result<AuthTokensDto>>, TenantTransitionTransaction<AssumeTenantCommand>>();
        services.AddScoped<IPipelineBehavior<ExitAssumeCommand, Result<AuthTokensDto>>, TenantTransitionTransaction<ExitAssumeCommand>>();
    }
}
