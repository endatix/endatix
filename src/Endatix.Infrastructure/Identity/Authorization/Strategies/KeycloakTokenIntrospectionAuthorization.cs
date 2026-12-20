using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Infrastructure.Result;
using Endatix.Infrastructure.Identity;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Identity.Authentication.Providers;
using Endatix.Infrastructure.Identity.Authorization;
using Endatix.Infrastructure.Identity.Provisioning;
using Endatix.Infrastructure.Multitenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Endatix.Infrastructure.Identity.Authorization.Strategies;

[method: SuppressMessage("csharpsquid", "S107:Methods should not have too many parameters", Justification = "DI constructor of the Keycloak strategy; grouping the collaborators into a holder adds a type with no behaviour.")]
internal sealed class KeycloakTokenIntrospectionAuthorization(
    AuthProviderRegistry authProviderRegistry,
    IOptions<KeycloakOptions> keycloakOptions,
    IExternalAuthorizationMapper externalAuthorizationMapper,
    IHttpContextAccessor httpContextAccessor,
    IKeycloakTokenIntrospectionService tokenIntrospectionService,
    KeycloakExternalIdentityProfileResolver identityProfileResolver,
    IExternalAppUserProvisioner externalAppUserProvisioner,
    IPlatformAdminLocalApprovalGate platformAdminLocalApprovalGate,
    IExternalAccountLock externalAccountLock,
    ILogger<KeycloakTokenIntrospectionAuthorization> logger
    ) : IAuthorizationStrategy
{
    /// <inheritdoc />
    public bool CanHandle(ClaimsPrincipal principal)
    {
        var issuer = principal.GetIssuer();
        if (issuer is null)
        {
            return false;
        }

        var activeProvider = authProviderRegistry
            .GetActiveProviders()
            .FirstOrDefault(provider => provider.CanHandle(issuer, string.Empty));

        return activeProvider is KeycloakAuthProvider;
    }

    /// <inheritdoc />
    public async Task<Result<AuthorizationData>> GetAuthorizationDataAsync(ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        var keycloakSettings = keycloakOptions.Value;
        if (RejectRequest(principal, keycloakSettings) is { } rejection)
        {
            return rejection;
        }

        if (keycloakSettings.Authorization is null || keycloakSettings.Authorization.RoleMappings is not { Count: > 0 })
        {
            if (await RefuseLockedAsync(GetExternalSubjectId(principal), keycloakSettings.DefaultTenantId, cancellationToken) is { } locked)
            {
                return locked;
            }

            return Result.Success(AuthorizationData.ForAuthenticatedUser(
                userId: principal.GetUserId() ?? string.Empty,
                tenantId: keycloakSettings.DefaultTenantId,
                roles: [],
                permissions: []));
        }

        var accessTokenResult = ResolveAccessToken();
        if (!accessTokenResult.IsSuccess)
        {
            return accessTokenResult.ToErrorResult<AuthorizationData>();
        }

        var accessToken = accessTokenResult.Value;

        try
        {
            var introspectionResult = await tokenIntrospectionService.IntrospectAsync(accessToken, keycloakSettings, cancellationToken);
            if (!introspectionResult.IsSuccess)
            {
                return introspectionResult.ToErrorResult<AuthorizationData>();
            }

            var mappingResult = await externalAuthorizationMapper.MapToAppRolesAsync(
                introspectionResult.Value.ExternalRoles,
                keycloakSettings.Authorization.RoleMappings,
                keycloakSettings.DefaultTenantId,
                cancellationToken);
            if (!mappingResult.IsSuccess)
            {
                return Result.Error(mappingResult.ErrorMessage!);
            }

            var subject = GetExternalSubjectId(principal);
            if (string.IsNullOrWhiteSpace(subject))
            {
                return Result<AuthorizationData>.Unauthorized("External subject id is required.");
            }

            if (!RequiresHubAppUser(mappingResult))
            {
                if (await RefuseLockedAsync(subject, keycloakSettings.DefaultTenantId, cancellationToken) is { } locked)
                {
                    return locked;
                }

                return await BuildAuthorizationDataAsync(
                    new MappedAuthorization(
                        keycloakSettings.DefaultTenantId,
                        AuthProviders.Keycloak,
                        subject,
                        UserId: subject,
                        ProvisionedUserId: null,
                        mappingResult),
                    cancellationToken);
            }

            var identityProfileResult = await identityProfileResolver.ResolveAsync(
                keycloakSettings.DefaultTenantId,
                AuthProviders.Keycloak,
                subject,
                principal,
                introspectionResult.Value.Profile,
                accessToken,
                cancellationToken);
            if (!identityProfileResult.IsSuccess)
            {
                return identityProfileResult.ToErrorResult<AuthorizationData>();
            }

            var provisionResult = await externalAppUserProvisioner.ProvisionAsync(
                keycloakSettings.DefaultTenantId,
                AuthProviders.Keycloak,
                subject,
                mappingResult.Roles,
                identityProfileResult.Value,
                cancellationToken);
            if (!provisionResult.IsSuccess)
            {
                return RejectProvisioning(provisionResult, subject, keycloakSettings.DefaultTenantId);
            }

            return await BuildAuthorizationDataAsync(
                new MappedAuthorization(
                    keycloakSettings.DefaultTenantId,
                    AuthProviders.Keycloak,
                    subject,
                    UserId: provisionResult.Value.Id.ToString(),
                    ProvisionedUserId: provisionResult.Value.Id,
                    mappingResult),
                cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Error getting authorization data from Keycloak");
            return Result.Unavailable("Failed to get authorization data from Keycloak");
        }
    }

    /// <summary>
    /// Refused data when the stored user of this identity is locked by an administrator. The requests that skip the
    /// provisioner still honour the lock, as the provisioned ones do.
    /// </summary>
    private async Task<Result<AuthorizationData>?> RefuseLockedAsync(string? subject, long tenantId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(subject)
            || !await externalAccountLock.IsDeactivatedAsync(tenantId, AuthProviders.Keycloak, subject, cancellationToken))
        {
            return null;
        }

        logger.LogWarning("Refused external user {ExternalSubjectId} from {AuthProvider}: locked by an administrator.", subject, AuthProviders.Keycloak);
        return Result.Success(AuthorizationData.ForRefusedAccount(subject, tenantId));
    }

    /// <summary>
    /// A user locked by an administrator gets refused data, cached like any other, so each request answers 401 until
    /// the account changes. A user refused the tenant is marked for the tenant check's approval message.
    /// </summary>
    private Result<AuthorizationData> RejectProvisioning(Result<AppUser> provisionResult, string subject, long tenantId)
    {
        if (provisionResult.Status == ResultStatus.Unauthorized)
        {
            return Result.Success(AuthorizationData.ForRefusedAccount(subject, tenantId));
        }

        if (provisionResult.IsForbidden())
        {
            TenantAccessDenial.Mark(httpContextAccessor.HttpContext);
        }

        return provisionResult.ToErrorResult<AuthorizationData>();
    }

    private Result<AuthorizationData>? RejectRequest(ClaimsPrincipal principal, KeycloakOptions keycloakSettings)
    {
        if (!CanHandle(principal))
        {
            return Result.Error("Provider cannot handle the given issuer");
        }

        if (keycloakSettings.DefaultTenantId <= 0)
        {
            return Result.Forbidden("Tenant ID is required");
        }

        return null;
    }

    private async Task<Result<AuthorizationData>> BuildAuthorizationDataAsync(
        MappedAuthorization mapped,
        CancellationToken cancellationToken)
    {
        var filteredAuthorization = await platformAdminLocalApprovalGate.ApplyAsync(
            mapped.TenantId,
            mapped.AuthProvider,
            mapped.ExternalSubjectId,
            mapped.ProvisionedUserId,
            new MappedRoleGrants(mapped.Mapping.Roles, mapped.Mapping.Permissions, mapped.Mapping.ExpiresAt),
            cancellationToken);

        return Result.Success(AuthorizationData.ForAuthenticatedUser(
            userId: mapped.UserId,
            tenantId: mapped.TenantId,
            roles: filteredAuthorization.Roles,
            permissions: filteredAuthorization.Permissions,
            expiresAt: filteredAuthorization.ExpiresAt ?? default) with
        { LocalUserId = mapped.ProvisionedUserId });
    }

    private readonly record struct MappedAuthorization(
        long TenantId,
        string AuthProvider,
        string ExternalSubjectId,
        string UserId,
        long? ProvisionedUserId,
        IExternalAuthorizationMapper.MappingResult Mapping);

    private Result<string> ResolveAccessToken()
    {
        var accessToken = BearerAccessTokenResolver.Resolve(httpContextAccessor);
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return Result<string>.Error("Access token is not found");
        }

        return Result.Success(accessToken);
    }

    private static string? GetExternalSubjectId(ClaimsPrincipal principal)
    {
        return principal.FindFirst(ClaimNames.UserId)?.Value ??
            principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    }

    private static bool RequiresHubAppUser(IExternalAuthorizationMapper.MappingResult mappingResult)
    {
        return mappingResult.Roles.Any(role =>
                string.Equals(role, SystemRole.Admin.Name, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(role, SystemRole.PlatformAdmin.Name, StringComparison.OrdinalIgnoreCase)) ||
            mappingResult.Permissions.Contains(Actions.Access.Hub, StringComparer.OrdinalIgnoreCase);
    }
}
