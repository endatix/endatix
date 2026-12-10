using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Endatix.Core.Infrastructure.Result;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Identity.Provisioning;

/// <summary>
/// Provides AppUser provisioning functionality.
/// </summary>
/// <param name="identityDbContext">The identity database context.</param>
/// <param name="userManager">The user manager.</param>
/// <param name="logger">The logger.</param>
internal sealed class ExternalAppUserProvisioner(
    AppIdentityDbContext identityDbContext,
    UserManager<AppUser> userManager,
    ILogger<ExternalAppUserProvisioner> logger) : IExternalAppUserProvisioner
{
    private const int MAX_USER_NAME_LENGTH = 256;
    private const string DUPLICATE_EMAIL_MESSAGE = "Email already in use.";
    private const string APP_USER_EMAIL_REQUIRED_MESSAGE = "App user email is required.";
    private const string TENANT_REQUIRED_MESSAGE = "Tenant ID is required.";
    private const string PROVISIONING_FAILED_MESSAGE = "Failed to provision external user.";
    private const int MAX_NAME_ATTEMPTS = 3;
    private const string TENANT_MISMATCH_MESSAGE = "External user is not approved for this tenant.";
    internal const string TENANT_MISMATCH_DOCS =
        "https://docs.endatix.com/docs/guides/upgrading/v0-9-2#keycloak-users-at-another-tenant";
    private static readonly string[] _duplicateEmailIndexNames =
    [
        AppUser.UniqueConstraints.EmailPerTenant,
        "IX_AspNetUsers_TenantId_NormalizedEmail"
    ];
    private static readonly string[] _externalIdentityConstraintNames =
    [
        AppUser.UniqueConstraints.ExternalIdentityPerTenant,
        "UserNameIndex",
        "PK_UserLogins",
        "PK_AspNetUserLogins"
    ];

    private readonly ExternalSignInWrite _signInWrite = new(identityDbContext);

    public async Task<Result<AppUser>> ProvisionAsync(
        long tenantId,
        string authProvider,
        string externalSubjectId,
        IReadOnlyCollection<string> mappedAppRoles,
        ExternalIdentityProfile identityProfile,
        CancellationToken cancellationToken)
    {
        if (RejectRequest(tenantId, mappedAppRoles) is { } rejection)
        {
            return rejection;
        }

        if (RequireEmail(identityProfile) is null)
        {
            return Result<AppUser>.Invalid(new ValidationError(APP_USER_EMAIL_REQUIRED_MESSAGE));
        }

        var existingUser = await FindByExternalKeyAsync(tenantId, authProvider, externalSubjectId, cancellationToken);
        if (existingUser is not null)
        {
            return await ProcessExistingUserAsync(existingUser, new(tenantId, externalSubjectId, identityProfile, mappedAppRoles), cancellationToken);
        }

        var semaphore = ExternalProvisioningLock.Get(tenantId, authProvider, externalSubjectId);
        await semaphore.WaitAsync(cancellationToken);
        try
        {
            var user = await FindByExternalKeyAsync(tenantId, authProvider, externalSubjectId, cancellationToken);
            if (user is not null)
            {
                return await ProcessExistingUserAsync(user, new(tenantId, externalSubjectId, identityProfile, mappedAppRoles), cancellationToken);
            }

            return await ProvisionNewUserAsync(
                tenantId,
                authProvider,
                externalSubjectId,
                identityProfile,
                mappedAppRoles,
                cancellationToken);
        }
        catch (DbUpdateException ex)
        {
            if (IsDuplicateEmailConstraintViolation(ex))
            {
                logger.LogWarning(
                    ex,
                    "Rejected AppUser provisioning for provider {AuthProvider}, subject {ExternalSubjectId}, tenant {TenantId} because email is already in use.",
                    authProvider,
                    externalSubjectId,
                    tenantId);

                return Result<AppUser>.Conflict(DUPLICATE_EMAIL_MESSAGE);
            }

            if (IsExternalIdentityConstraintViolation(ex))
            {
                return await RecoverExternalIdentityRaceAsync(tenantId, authProvider, externalSubjectId, identityProfile, mappedAppRoles, ex, cancellationToken);
            }

            throw;
        }
        finally
        {
            semaphore.Release();
        }
    }

    private static Result<AppUser>? RejectRequest(long tenantId, IReadOnlyCollection<string> mappedAppRoles)
    {
        if (tenantId <= 0)
        {
            return Result<AppUser>.Invalid(new ValidationError(TENANT_REQUIRED_MESSAGE));
        }

        if (mappedAppRoles.Count == 0)
        {
            return Result<AppUser>.NotFound("No mapped Hub AppUser roles.");
        }

        return null;
    }

    private Task<AppUser?> FindByExternalKeyAsync(
        long tenantId,
        string authProvider,
        string externalSubjectId,
        CancellationToken cancellationToken)
    {
        return identityDbContext.Users
            .FirstOrDefaultAsync(user =>
                user.TenantId == tenantId &&
                user.AuthProvider == authProvider &&
                user.ExternalSubjectId == externalSubjectId,
                cancellationToken);
    }

    /// <summary>
    /// Finds the user with this external identity at any tenant other than <see cref="ExternalKey.TenantId"/>, tenant 0
    /// included.
    /// </summary>
    private Task<AppUser?> FindAtAnotherTenantAsync(ExternalKey key, CancellationToken cancellationToken) =>
        identityDbContext.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(user =>
                user.TenantId != key.TenantId &&
                user.AuthProvider == key.AuthProvider &&
                user.ExternalSubjectId == key.SubjectId,
                cancellationToken);

    /// <summary>
    /// Refuses a sign-in for a user stored at another tenant. Sign-in never changes a user's tenant: tenant 0 is also
    /// where removing a user's access puts them.
    /// </summary>
    private Result<AppUser> RefuseUserAtAnotherTenant(AppUser user, long tenantId)
    {
        logger.LogWarning(
            "Rejected {AuthProvider} sign-in for user {UserId}: the user belongs to tenant {UserTenantId}, but the configured DefaultTenantId is {DefaultTenantId}. Approve the user at that tenant, see {DocsUrl}.",
            user.AuthProvider,
            user.Id,
            user.TenantId,
            tenantId,
            TENANT_MISMATCH_DOCS);

        return Result<AppUser>.Forbidden(TENANT_MISMATCH_MESSAGE);
    }

    /// <summary>
    /// An administrator's lock ends the user's sessions (unauthorized); any other lock in force refuses the sign-in
    /// (forbidden).
    /// </summary>
    private async Task<Result<AppUser>?> RefuseLockedAsync(AppUser user)
    {
        if (AccountLock.IsDeactivated(user.LockoutEnd))
        {
            logger.LogWarning("Refused external user {UserId} from {AuthProvider}: locked by an administrator.", user.Id, user.AuthProvider);
            return Result<AppUser>.Unauthorized("External user is locked by an administrator.");
        }

        if (!await userManager.IsLockedOutAsync(user))
        {
            return null;
        }

        logger.LogWarning("Blocked locked-out external user {UserId} from authenticating via {AuthProvider}.", user.Id, user.AuthProvider);
        return Result<AppUser>.Forbidden("External user is locked out.");
    }

    private async Task<Result<AppUser>> ProcessExistingUserAsync(
        AppUser user,
        ExternalSignIn signIn,
        CancellationToken cancellationToken)
    {
        if (RequireEmail(signIn.Profile) is not { } email)
        {
            return Result<AppUser>.Invalid(new ValidationError(APP_USER_EMAIL_REQUIRED_MESSAGE));
        }

        try
        {
            ExternalNames names = new(signIn.TenantId, email, BuildExternalUserName(user.AuthProvider, signIn.SubjectId));
            if (await RefreshIdentityAsync(user, names, cancellationToken) is { } refused)
            {
                return refused;
            }

            ExternalSignInColumns columns = new(
                signIn.Profile.DisplayName ?? user.DisplayName,
                DateTimeOffset.UtcNow,
                RolesJson(signIn.Roles));
            return await _signInWrite.TryWriteAsync(user, columns, cancellationToken)
                ? Result<AppUser>.Success(user)
                : await RefuseChangedUserAsync(user, cancellationToken);
        }
        catch (DbUpdateException ex) when (IsDuplicateEmailConstraintViolation(ex))
        {
            logger.LogWarning(
                ex,
                "Rejected AppUser profile refresh for user {UserId} because email is already in use.",
                user.Id);

            return Result<AppUser>.Conflict(DUPLICATE_EMAIL_MESSAGE);
        }
    }

    /// <summary>
    /// Brings the email and user name up to date, refusing a user who is locked or no longer at the tenant. Those go
    /// through <see cref="UserManager{TUser}"/>, which saves the whole row and checks <c>ConcurrencyStamp</c>: when a
    /// parallel request saved first, the row is reloaded, checked again, and the step runs once more, by when that
    /// request has usually made the same change. An email and a user name change are two saves, so two retries.
    /// </summary>
    private async Task<Result<AppUser>?> RefreshIdentityAsync(AppUser user, ExternalNames names, CancellationToken cancellationToken)
    {
        IdentityResult result;
        var attempts = 0;
        do
        {
            if (await RefuseStoredUserAsync(user, names.TenantId) is { } refused)
            {
                return refused;
            }

            result = await ApplyNamesAsync(user, names);
        }
        while (++attempts < MAX_NAME_ATTEMPTS && await ReloadAfterConcurrencyFailureAsync(user, result, cancellationToken));

        return result.Succeeded ? null : ToErrorResult<AppUser>(result);
    }

    /// <summary>Reloads the row when another save won the race. Returns whether it did, so the step should run again.</summary>
    private async Task<bool> ReloadAfterConcurrencyFailureAsync(AppUser user, IdentityResult result, CancellationToken cancellationToken)
    {
        if (!IsConcurrencyFailure(result))
        {
            return false;
        }

        await identityDbContext.Entry(user).ReloadAsync(cancellationToken);
        return true;
    }

    /// <summary>Refuses a user deleted, moved off <paramref name="tenantId"/>, or locked since the request found it.</summary>
    private async Task<Result<AppUser>?> RefuseStoredUserAsync(AppUser user, long tenantId)
    {
        if (identityDbContext.Entry(user).State == EntityState.Detached)
        {
            return Result<AppUser>.Error(PROVISIONING_FAILED_MESSAGE);
        }

        return user.TenantId == tenantId
            ? await RefuseLockedAsync(user)
            : RefuseUserAtAnotherTenant(user, tenantId);
    }

    private async Task<IdentityResult> ApplyNamesAsync(AppUser user, ExternalNames names)
    {
        if (!string.Equals(user.Email, names.Email, StringComparison.OrdinalIgnoreCase))
        {
            var setEmailResult = await userManager.SetEmailAsync(user, names.Email);
            if (!setEmailResult.Succeeded)
            {
                return setEmailResult;
            }
        }

        return string.Equals(user.UserName, names.UserName, StringComparison.Ordinal)
            ? IdentityResult.Success
            : await userManager.SetUserNameAsync(user, names.UserName);
    }

    /// <summary>The row changed after it was loaded: refused for the reason now stored, never written.</summary>
    private async Task<Result<AppUser>> RefuseChangedUserAsync(AppUser loaded, CancellationToken cancellationToken)
    {
        var stored = await identityDbContext.Users.IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(user => user.Id == loaded.Id, cancellationToken);
        if (stored is null)
        {
            return Result<AppUser>.Error(PROVISIONING_FAILED_MESSAGE);
        }

        if (stored.TenantId != loaded.TenantId)
        {
            return RefuseUserAtAnotherTenant(stored, loaded.TenantId);
        }

        return await RefuseLockedAsync(stored) ?? Result<AppUser>.Error(PROVISIONING_FAILED_MESSAGE);
    }

    private async Task<Result<AppUser>> ProvisionNewUserAsync(
        long tenantId,
        string authProvider,
        string externalSubjectId,
        ExternalIdentityProfile identityProfile,
        IReadOnlyCollection<string> mappedAppRoles,
        CancellationToken cancellationToken)
    {
        if (await FindAtAnotherTenantAsync(new(tenantId, authProvider, externalSubjectId), cancellationToken) is { } storedElsewhere)
        {
            return RefuseUserAtAnotherTenant(storedElsewhere, tenantId);
        }

        AppUser user = new()
        {
            TenantId = tenantId,
            AuthProvider = authProvider,
            ExternalSubjectId = externalSubjectId,
            UserName = BuildExternalUserName(authProvider, externalSubjectId),
            Email = RequireEmail(identityProfile),
            EmailConfirmed = true,
            DisplayName = identityProfile.DisplayName,
            LastLoginAt = DateTimeOffset.UtcNow,
            ExternalRolesJson = RolesJson(mappedAppRoles),
            LockoutEnabled = true
        };

        var createResult = await userManager.CreateAsync(user);
        if (!createResult.Succeeded)
        {
            var recoveredResult = await TryRecoverExternalIdentityRaceAsync(
                createResult,
                tenantId,
                authProvider,
                externalSubjectId,
                identityProfile,
                mappedAppRoles,
                cancellationToken);
            if (recoveredResult is not null)
            {
                return recoveredResult;
            }

            return ToErrorResult<AppUser>(createResult);
        }

        var loginResult = await userManager.AddLoginAsync(
            user,
            new UserLoginInfo(authProvider, externalSubjectId, authProvider));
        if (!loginResult.Succeeded)
        {
            var recoveredResult = await TryRecoverExternalIdentityRaceAsync(
                loginResult,
                tenantId,
                authProvider,
                externalSubjectId,
                identityProfile,
                mappedAppRoles,
                cancellationToken);
            if (recoveredResult is not null)
            {
                return recoveredResult;
            }

            return ToErrorResult<AppUser>(loginResult);
        }

        logger.LogInformation(
            "Provisioned external Hub AppUser {UserId} for provider {AuthProvider}, tenant {TenantId}.",
            user.Id,
            authProvider,
            tenantId);

        return Result<AppUser>.Success(user);
    }

    private async Task<Result<AppUser>?> TryRecoverExternalIdentityRaceAsync(
        IdentityResult result,
        long tenantId,
        string authProvider,
        string externalSubjectId,
        ExternalIdentityProfile identityProfile,
        IReadOnlyCollection<string> mappedAppRoles,
        CancellationToken cancellationToken)
    {
        if (!IsExternalIdentityConflict(result))
        {
            return null;
        }

        var recoveredUser = await FindByExternalKeyAsync(tenantId, authProvider, externalSubjectId, cancellationToken);
        return recoveredUser is null
            ? null
            : await ProcessExistingUserAsync(recoveredUser, new(tenantId, externalSubjectId, identityProfile, mappedAppRoles), cancellationToken);
    }

    private async Task<Result<AppUser>> RecoverExternalIdentityRaceAsync(
        long tenantId,
        string authProvider,
        string externalSubjectId,
        ExternalIdentityProfile identityProfile,
        IReadOnlyCollection<string> mappedAppRoles,
        Exception exception,
        CancellationToken cancellationToken)
    {
        logger.LogWarning(
            exception,
            "Recovered AppUser provisioning race for provider {AuthProvider}, subject {ExternalSubjectId}, tenant {TenantId}.",
            authProvider,
            externalSubjectId,
            tenantId);

        var recoveredUser = await FindByExternalKeyAsync(tenantId, authProvider, externalSubjectId, cancellationToken);
        return recoveredUser is not null
            ? await ProcessExistingUserAsync(recoveredUser, new(tenantId, externalSubjectId, identityProfile, mappedAppRoles), cancellationToken)
            : Result<AppUser>.Error(PROVISIONING_FAILED_MESSAGE);
    }

    private static Result<T> ToErrorResult<T>(IdentityResult result)
    {
        return Result<T>.Error(new ErrorList(result.Errors.Select(error => error.Description)));
    }

    internal static string BuildExternalUserName(string authProvider, string externalSubjectId)
    {
        var providerPart = ToAlphaNumeric(authProvider);
        var subjectPart = ToAlphaNumeric(externalSubjectId);
        var hashSuffix = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{authProvider}:{externalSubjectId}")))[..12];

        var maxSubjectLength = Math.Max(0, MAX_USER_NAME_LENGTH - providerPart.Length - hashSuffix.Length);
        if (subjectPart.Length > maxSubjectLength)
        {
            subjectPart = subjectPart[..maxSubjectLength];
        }

        return $"{providerPart}{subjectPart}{hashSuffix}";
    }

    private static string ToAlphaNumeric(string value)
    {
        string alphaNumeric = new(value.Where(char.IsLetterOrDigit).ToArray());
        return string.IsNullOrWhiteSpace(alphaNumeric) ? "External" : alphaNumeric;
    }

    private readonly record struct ExternalKey(long TenantId, string AuthProvider, string SubjectId);

    /// <summary>What one external sign-in brings: the tenant it signs in to, the subject, its profile, and the app roles it maps to.</summary>
    private sealed record ExternalSignIn(long TenantId, string SubjectId, ExternalIdentityProfile Profile, IReadOnlyCollection<string> Roles);

    /// <summary>The tenant, email and user name a stored external user should have.</summary>
    private readonly record struct ExternalNames(long TenantId, string Email, string UserName);

    private static string RolesJson(IReadOnlyCollection<string> roles) =>
        JsonSerializer.Serialize(roles.OrderBy(role => role).ToArray());

    private static string? RequireEmail(ExternalIdentityProfile identityProfile)
    {
        return string.IsNullOrWhiteSpace(identityProfile.Email) ? null : identityProfile.Email.Trim();
    }

    private static bool IsDuplicateEmailConstraintViolation(DbUpdateException dbUpdateException)
    {
        return _duplicateEmailIndexNames.Any(indexName =>
            dbUpdateException.ToString().Contains(indexName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsExternalIdentityConstraintViolation(DbUpdateException dbUpdateException)
    {
        return _externalIdentityConstraintNames.Any(constraintName =>
            dbUpdateException.ToString().Contains(constraintName, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsConcurrencyFailure(IdentityResult result)
    {
        return result.Errors.Any(error => error.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure));
    }

    private static bool IsExternalIdentityConflict(IdentityResult result)
    {
        return result.Errors.Any(error =>
            error.Code.Contains("Duplicate", StringComparison.OrdinalIgnoreCase) ||
            error.Code.Contains("LoginAlreadyAssociated", StringComparison.OrdinalIgnoreCase));
    }
}
