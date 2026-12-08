using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Entities;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Paging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity.ListUsers;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Infrastructure.Data.Querying;
using Endatix.Infrastructure.Identity.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Endatix.Infrastructure.Identity.Users;

/// <summary>
/// Implements the user service by leveraging the integration with ASP.NET Core Identity including the registered <see cref="AppUser" /> persisted object />
/// </summary>
[method: SuppressMessage("csharpsquid", "S107:Methods should not have too many parameters", Justification = "Public DI constructor consumed by endatix-saas; grouping the collaborators into holders would break it and adds types with no behaviour.")]
public sealed class AppUserService(
    UserManager<AppUser> userManager,
    ITenantContext tenantContext,
    AppIdentityDbContext identityDbContext,
    AppDbContext appDbContext,
    IEmailVerificationService emailVerificationService,
    IUserContext userContext,
    IRelationalSubstringLikeFilter substringLikeFilter,
    IAuthorizationCache authorizationCache,
    IRoleManagementService roleManagementService,
    IDateTimeProvider dateTimeProvider,
    ILogger<AppUserService> logger) : IUserService
{
    private const string SELF_REMOVAL_FORBIDDEN_MESSAGE = "You cannot remove your own tenant access.";
    private const string LAST_TENANT_ADMIN_REMOVAL_FORBIDDEN_MESSAGE = "Cannot remove the last active tenant admin.";
    private const string SELF_LOCKOUT_FORBIDDEN_MESSAGE = "You cannot lock out your own account.";

    /// <inheritdoc />
    public async Task<Result<Paged<UserWithRoles>>> ListUsersAsync(
        SearchablePageRequest paging,
        UserListCriteria criteria,
        CancellationToken cancellationToken = default)
    {
        var tenantId = tenantContext.TenantId;
        var now = dateTimeProvider.UtcNow;

        var filteredUsers = identityDbContext.Users
            .AsNoTracking()
            .Where(user => user.TenantId == tenantId)
            .Where(user =>
                user.UserName != null &&
                user.UserName != string.Empty);

        filteredUsers = ApplyStatusFilter(filteredUsers, criteria.Status, now);
        filteredUsers = ApplyRoleFilter(filteredUsers, criteria.Role);
        filteredUsers = ApplySearchFilter(filteredUsers, paging.Search);
        filteredUsers = filteredUsers.WhereUtcRange(user => user.LastLoginAt, criteria.LastLogin);

        var resolved = paging.Paging.ForTotal(await filteredUsers.CountAsync(cancellationToken));

        var pageUsers = await ApplyUserListOrdering(filteredUsers, criteria.Sort)
            .Skip(resolved.Skip)
            .Take(resolved.PageSize)
            .Select(user => new
            {
                user.Id,
                UserName = user.UserName!,
                user.Email,
                user.EmailConfirmed,
                user.AuthProvider,
                user.LockoutEnd,
                user.DisplayName,
                user.LastLoginAt,
                user.ExternalRolesJson
            })
            .ToListAsync(cancellationToken);

        var userIds = pageUsers.Select(user => user.Id).ToList();
        var rolesByUserId = new Dictionary<long, List<string>>();

        if (userIds.Count > 0)
        {
            var roleRows = await identityDbContext.UserRoles
                .AsNoTracking()
                .Where(userRole => userIds.Contains(userRole.UserId))
                .Join(
                    identityDbContext.Roles.AsNoTracking(),
                    userRole => userRole.RoleId,
                    appRole => appRole.Id,
                    (userRole, appRole) => new
                    {
                        userRole.UserId,
                        appRole.Name
                    })
                .Where(userRole => userRole.Name != null)
                .ToListAsync(cancellationToken);

            rolesByUserId = roleRows
                .GroupBy(userRole => userRole.UserId)
                .ToDictionary(
                    group => group.Key,
                    group => group
                        .Select(userRole => userRole.Name!)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(roleName => roleName)
                        .ToList());
        }

        IReadOnlyList<UserWithRoles> usersResult = pageUsers
            .Select(user =>
            {
                return new UserWithRoles
                {
                    Id = user.Id,
                    UserName = user.UserName,
                    Email = user.Email,
                    IsVerified = IsVerified(user.AuthProvider, user.EmailConfirmed),
                    AuthProvider = user.AuthProvider,
                    IsExternal = user.AuthProvider != AuthProviders.Endatix,
                    IsLockedOut = AccountLock.IsLockedOut(user.LockoutEnd, now),
                    DisplayName = user.DisplayName,
                    LastLoginAt = user.LastLoginAt,
                    Roles = user.AuthProvider != AuthProviders.Endatix
                        ? ReadExternalRoles(user.Id, user.ExternalRolesJson)
                        : rolesByUserId.GetValueOrDefault(user.Id) ?? []
                };
            })
            .ToList();

        return Result.Success(resolved.ToPaged(usersResult));
    }

    private static IOrderedQueryable<AppUser> ApplyUserListOrdering(
        IQueryable<AppUser> query,
        SortRequest<UserListSortBy>? sort)
    {
        // Preserve v1 default when sort is omitted: UserName then Email ascending.
        if (sort is null)
        {
            return query.OrderBy(user => user.UserName).ThenBy(user => user.Email);
        }

        var sortDescending = sort.IsDescending;
        return sort.Field switch
        {
            UserListSortBy.Email when sortDescending =>
                query.OrderByDescending(user => user.Email).ThenBy(user => user.Id),
            UserListSortBy.Email =>
                query.OrderBy(user => user.Email).ThenBy(user => user.Id),
            UserListSortBy.LastLoginAt when sortDescending =>
                query.OrderByDescending(user => user.LastLoginAt).ThenBy(user => user.Id),
            UserListSortBy.LastLoginAt =>
                query.OrderBy(user => user.LastLoginAt).ThenBy(user => user.Id),
            UserListSortBy.UserName when sortDescending =>
                query.OrderByDescending(user => user.UserName).ThenBy(user => user.Id),
            _ =>
                query.OrderBy(user => user.UserName).ThenBy(user => user.Id),
        };
    }

    private static IQueryable<AppUser> ApplyStatusFilter(IQueryable<AppUser> query, string? status, DateTimeOffset now)
    {
        return status switch
        {
            "active" => query
                .Where(user => user.EmailConfirmed || user.AuthProvider != AuthProviders.Endatix)
                .Where(AccountLock.NotLockedAt(now)),
            "pending" => query.Where(user => user.AuthProvider == AuthProviders.Endatix && !user.EmailConfirmed),
            "locked" => query.Where(AccountLock.LockedAt(now)),
            _ => query
        };
    }

    private IQueryable<AppUser> ApplyRoleFilter(IQueryable<AppUser> query, string? role)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            return query;
        }

        var normalizedRole = NormalizeRoleName(role);
        return query.Where(user =>
            (user.AuthProvider != AuthProviders.Endatix &&
                user.ExternalRolesJson != null &&
                user.ExternalRolesJson.ToUpper().Contains(normalizedRole)) ||
            identityDbContext.UserRoles.Any(userRole =>
                userRole.UserId == user.Id &&
                identityDbContext.Roles.Any(appRole =>
                    appRole.Id == userRole.RoleId &&
                    appRole.NormalizedName == normalizedRole)));
    }

    private IQueryable<AppUser> ApplySearchFilter(IQueryable<AppUser> query, string? search)
    {
        if (string.IsNullOrWhiteSpace(search))
        {
            return query;
        }

        var trimmedSearch = search.Trim();
        var userNameMatches = substringLikeFilter.WherePropertyMatchesLikeSubstring(
            query,
            nameof(AppUser.UserName),
            trimmedSearch);
        var emailMatches = substringLikeFilter.WherePropertyMatchesLikeSubstring(
            query,
            nameof(AppUser.Email),
            trimmedSearch);
        var displayNameMatches = substringLikeFilter.WherePropertyMatchesLikeSubstring(
            query,
            nameof(AppUser.DisplayName),
            trimmedSearch);

        return userNameMatches.Union(emailMatches).Union(displayNameMatches);
    }

    /// <inheritdoc />
    public async Task<Result<UserWithRoles>> GetUserWithRolesAsync(long userId, CancellationToken cancellationToken = default)
    {
        if (userId <= 0)
        {
            return Result.NotFound();
        }

        var tenantId = tenantContext.TenantId;
        var user = await identityDbContext.Users
            .AsNoTracking()
            .Where(user =>
                user.Id == userId &&
                user.TenantId == tenantId &&
                user.UserName != null &&
                user.UserName != string.Empty)
            .FirstOrDefaultAsync(cancellationToken);

        if (user is null)
        {
            return Result.NotFound();
        }

        var roles = user.IsExternal
            ? ReadExternalRoles(user.Id, user.ExternalRolesJson)
            : await GetAssignedRoleNamesAsync(user.Id, cancellationToken);

        UserWithRoles userWithRoles = new()
        {
            Id = user.Id,
            UserName = user.UserName!,
            Email = user.Email,
            IsVerified = user.IsVerified,
            AuthProvider = user.AuthProvider,
            IsExternal = user.IsExternal,
            IsLockedOut = AccountLock.IsLockedOut(user.LockoutEnd, dateTimeProvider.UtcNow),
            DisplayName = user.DisplayName,
            LastLoginAt = user.LastLoginAt,
            Roles = roles
        };

        return Result.Success(userWithRoles);
    }

    /// <inheritdoc />
    public async Task<Result<User>> GetUserAsync(ClaimsPrincipal claimsPrincipal, CancellationToken cancellationToken = default)
    {
        if (claimsPrincipal == null)
        {
            return Result.NotFound();
        }

        var user = await userManager.GetUserAsync(claimsPrincipal);
        if (user == null)
        {
            return Result.NotFound();
        }

        return Result.Success(user.ToUserEntity());
    }

    /// <inheritdoc />
    public async Task<Result<User>> GetUserAsync(long userId, CancellationToken cancellationToken = default)
    {
        if (userId <= 0)
        {
            return Result.NotFound();
        }

        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user == null)
        {
            return Result.NotFound();
        }

        return Result.Success(user.ToUserEntity());
    }

    /// <inheritdoc />
    public async Task<Result<User>> GetUserAsync(string email, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return Result.NotFound();
        }

        var user = await userManager.FindByEmailAsync(email.Trim());
        if (user == null)
        {
            return Result.NotFound();
        }

        return Result.Success(user.ToUserEntity());
    }

    /// <inheritdoc />
    public async Task<Result> RemoveUserAccessAsync(long userId, CancellationToken cancellationToken = default)
    {
        if (userId <= 0)
        {
            return Result.NotFound();
        }

        var tenantId = tenantContext.TenantId;
        var user = await FindCurrentTenantUserAsync(userId, tenantId, cancellationToken);
        if (user is null)
        {
            return Result.NotFound();
        }

        var removalGuard = await EnsureTenantAccessRemovalAllowedAsync(user, tenantId, cancellationToken);
        if (!removalGuard.IsSuccess)
        {
            return removalGuard;
        }

        return await RemoveTenantAccessAsync(user, tenantId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result> CancelUserInviteAsync(long userId, CancellationToken cancellationToken = default)
    {
        if (userId <= 0)
        {
            return Result.NotFound();
        }

        var tenantId = tenantContext.TenantId;
        var user = await FindCurrentTenantUserAsync(userId, tenantId, cancellationToken);
        if (user is null)
        {
            return Result.NotFound();
        }

        if (user.IsVerified)
        {
            return Result.Invalid(new ValidationError("Cannot cancel an invite after the user has activated their account."));
        }

        var removalGuard = await EnsureTenantAccessRemovalAllowedAsync(user, tenantId, cancellationToken);
        if (!removalGuard.IsSuccess)
        {
            return removalGuard;
        }

        var invalidateResult = await emailVerificationService.InvalidateVerificationTokensAsync(user.Id, cancellationToken);
        if (!invalidateResult.IsSuccess)
        {
            return invalidateResult;
        }

        return await RemoveTenantAccessAsync(user, tenantId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result> LockoutUserAsync(long userId, CancellationToken cancellationToken = default)
    {
        if (userId <= 0)
        {
            return Result.NotFound();
        }

        if (IsCurrentUser(userId))
        {
            return Result.Forbidden(SELF_LOCKOUT_FORBIDDEN_MESSAGE);
        }

        var tenantId = tenantContext.TenantId;
        var user = await FindCurrentTenantUserAsync(userId, tenantId, cancellationToken);
        if (user is null)
        {
            return Result.NotFound();
        }

        var accessGuard = await EnsureCallerCoversUserAccessAsync(user, cancellationToken);
        if (!accessGuard.IsSuccess)
        {
            return accessGuard;
        }

        // One transaction: the lock, the new stamp, the cleared refresh token and the event land together or not at all.
        var lockResult = await SaveEndingSessionsAsync(user, Lock, (tenant, actorUserId, occurredAt) =>
            tenant.RaiseUserLockedOut(actorUserId, user.Id, occurredAt), cancellationToken);
        if (!lockResult.IsSuccess)
        {
            return lockResult;
        }

        await authorizationCache.InvalidateAsync(user.Id.ToString(), tenantId, cancellationToken);
        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> UnlockUserAsync(long userId, CancellationToken cancellationToken = default)
    {
        if (userId <= 0)
        {
            return Result.NotFound();
        }

        var tenantId = tenantContext.TenantId;
        var user = await FindCurrentTenantUserAsync(userId, tenantId, cancellationToken);
        if (user is null)
        {
            return Result.NotFound();
        }

        var accessGuard = await EnsureCallerCoversUserAccessAsync(user, cancellationToken);
        if (!accessGuard.IsSuccess)
        {
            return accessGuard;
        }

        // Sessions from before the lock stay ended after the unlock. One transaction, so a failure leaves the account
        // locked and records nothing.
        var unlockResult = await SaveEndingSessionsAsync(user, Unlock, (tenant, actorUserId, occurredAt) =>
            tenant.RaiseUserUnlocked(actorUserId, user.Id, occurredAt), cancellationToken);
        if (!unlockResult.IsSuccess)
        {
            return unlockResult;
        }

        await authorizationCache.InvalidateAsync(user.Id.ToString(), tenantId, cancellationToken);
        return Result.Success();
    }

    private static void Lock(AppUser user)
    {
        user.LockoutEnabled = true;
        user.LockoutEnd = DateTimeOffset.MaxValue;
    }

    private static void Unlock(AppUser user)
    {
        user.LockoutEnd = null;
        user.AccessFailedCount = 0;
    }

    /// <summary>
    /// Applies <paramref name="change"/> to the tracked user, then saves it with a new stamp and no refresh token, so
    /// every session ends in the same save as the change. When the change moves the lockout, <paramref name="record"/>
    /// raises the event on the current tenant with the acting user and the time of the request; a repeated lock or
    /// unlock still ends sessions but records nothing. Both stores write in one transaction, so the change and its
    /// outbox row commit together.
    /// </summary>
    private async Task<Result> SaveEndingSessionsAsync(
        AppUser user,
        Action<AppUser> change,
        Action<Tenant, long, DateTime> record,
        CancellationToken cancellationToken)
    {
        if (!TryGetCurrentUserId(out var currentUserId))
        {
            return Result.Unauthorized();
        }

        // The acting administrator of an assumed session (act), else the caller, as the session's claims name them.
        var actorUserId = userContext.GetActorUserId() ?? currentUserId;
        var requestedAt = dateTimeProvider.UtcNow.UtcDateTime;
        EnsureOneDatabase(identityDbContext.Database, appDbContext.Database);
        return await InIdentityTransactionAsync(
            () => SaveAndRecordAsync(user.Id, change, tenant => record(tenant, actorUserId, requestedAt), cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// One attempt: reads the user inside the transaction, changes and saves it, then records the event on the current
    /// tenant when the lockout moved. A rerun after a commit whose reply was lost finds the change already made, so it
    /// records nothing again.
    /// </summary>
    private async Task<Result> SaveAndRecordAsync(
        long userId,
        Action<AppUser> change,
        Action<Tenant> record,
        CancellationToken cancellationToken)
    {
        // The guards read the user before the transaction began; read it again inside it, on every attempt.
        identityDbContext.ChangeTracker.Clear();
        var user = await identityDbContext.Users.FindAsync([userId], cancellationToken);
        var tenant = await appDbContext.Set<Tenant>().FindAsync([tenantContext.TenantId], cancellationToken);
        if (user is null || tenant is null)
        {
            return Result.NotFound();
        }

        var lockoutEnd = user.LockoutEnd;
        change(user);
        var saved = await RefreshSession.EndWithAsync(user, () => userManager.UpdateSecurityStampAsync(user));
        if (!saved.Succeeded)
        {
            return ToErrorResult(saved);
        }

        if (LockState(user.LockoutEnd) != LockState(lockoutEnd))
        {
            record(tenant);
            await appDbContext.SaveChangesAsync(cancellationToken);
        }

        return Result.Success();
    }

    /// <summary>
    /// Runs <paramref name="work"/> in an identity transaction that the app store joins, as in an audience link open,
    /// under the identity store's execution strategy, and commits only when the work succeeds. An attempt that does not
    /// commit rolls both stores back and leaves neither change tracker holding its changes, so a retry starts clean.
    /// </summary>
    private Task<Result> InIdentityTransactionAsync(Func<Task<Result>> work, CancellationToken cancellationToken)
    {
        var identity = identityDbContext.Database;
        return identity.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var section = new LockedSection(await identity.BeginTransactionAsync(ct), appDbContext);
            try
            {
                appDbContext.Database.SetDbConnection(identity.GetDbConnection());
                await appDbContext.Database.UseTransactionAsync(identity.CurrentTransaction!.GetDbTransaction(), ct);
                var result = await work();
                if (!result.IsSuccess)
                {
                    identityDbContext.ChangeTracker.Clear();
                    return result;
                }

                await section.CommitAsync(ct);
                return result;
            }
            catch
            {
                identityDbContext.ChangeTracker.Clear();
                throw;
            }
        }, cancellationToken);
    }

    /// <summary>
    /// The lockout as a lock or unlock changes it. An administrator's lock reads back from PostgreSQL a little under
    /// <see cref="DateTimeOffset.MaxValue"/>, so every such end counts as one value.
    /// </summary>
    private static DateTimeOffset? LockState(DateTimeOffset? lockoutEnd) =>
        AccountLock.IsDeactivated(lockoutEnd) ? AccountLock.DeactivatedFrom : lockoutEnd;

    /// <summary>
    /// Lock and unlock write the user and its outbox row in one transaction, which needs the identity and app stores in
    /// one database. Refuses a host that gives them different connection strings, rather than writing to the wrong one.
    /// </summary>
    /// <exception cref="InvalidOperationException">The two stores have different connection strings.</exception>
    internal static void EnsureOneDatabase(DatabaseFacade identity, DatabaseFacade app)
    {
        // A context already joined in this request shares the connection itself.
        if (ReferenceEquals(identity.GetDbConnection(), app.GetDbConnection())
            || string.Equals(identity.GetConnectionString(), app.GetConnectionString(), StringComparison.Ordinal))
        {
            return;
        }

        throw new InvalidOperationException(
            $"Locking or unlocking a user needs {nameof(AppIdentityDbContext)} and {nameof(AppDbContext)} in one database, but their connection strings differ.");
    }

    private Task<AppUser?> FindCurrentTenantUserAsync(long userId, long tenantId, CancellationToken cancellationToken)
    {
        return identityDbContext.Users
            .FirstOrDefaultAsync(appUser => appUser.Id == userId && appUser.TenantId == tenantId, cancellationToken);
    }

    private async Task<Result> EnsureTenantAccessRemovalAllowedAsync(AppUser user, long tenantId, CancellationToken cancellationToken)
    {
        if (IsCurrentUser(user.Id))
        {
            return Result.Forbidden(SELF_REMOVAL_FORBIDDEN_MESSAGE);
        }

        // The access check comes first, so a caller who may not touch the user learns nothing about the tenant's admins.
        var accessGuard = await EnsureCallerCoversUserAccessAsync(user, cancellationToken);
        if (!accessGuard.IsSuccess)
        {
            return accessGuard;
        }

        return await RemovingUserWouldLeaveTenantWithoutActiveAdminAsync(user, tenantId, cancellationToken)
            ? Result.Conflict(LAST_TENANT_ADMIN_REMOVAL_FORBIDDEN_MESSAGE)
            : Result.Success();
    }

    /// <summary>
    /// Removing, locking out or restoring a user moves all of their access, so the caller must hold every role they
    /// have, as for taking those roles away (Admin holds all). Only a platform administrator may change a platform
    /// administrator.
    /// </summary>
    /// <remarks>An external user's roles come from their identity provider, so those count too.</remarks>
    private async Task<Result> EnsureCallerCoversUserAccessAsync(AppUser user, CancellationToken cancellationToken)
    {
        var roleNames = (await GetAssignedRoleNamesAsync(user.Id, cancellationToken)).ToList();
        if (user.IsExternal)
        {
            roleNames.AddRange(ReadExternalRoles(user.Id, user.ExternalRolesJson));
        }

        var platformAdminGuard = await roleManagementService.EnsureCurrentUserCanModifyPlatformAdminUserAsync(roleNames, cancellationToken);
        if (!platformAdminGuard.IsSuccess)
        {
            return platformAdminGuard;
        }

        return await roleManagementService.EnsureCurrentUserCanGrantRolesAsync(roleNames, cancellationToken);
    }

    private bool IsCurrentUser(long userId) =>
        TryGetCurrentUserId(out var currentUserId) && currentUserId == userId;

    private bool TryGetCurrentUserId(out long currentUserId) =>
        long.TryParse(userContext.GetCurrentUserId(), out currentUserId);

    private async Task<bool> RemovingUserWouldLeaveTenantWithoutActiveAdminAsync(
        AppUser user,
        long tenantId,
        CancellationToken cancellationToken)
    {
        if (!user.IsVerified)
        {
            return false;
        }

        var userHasTenantAdminRole = await UserHasTenantAdminRoleAsync(user.Id, cancellationToken);
        if (!userHasTenantAdminRole)
        {
            return false;
        }

        return !await TenantHasAnotherActiveAdminAsync(user.Id, tenantId, cancellationToken);
    }

    private Task<bool> UserHasTenantAdminRoleAsync(long userId, CancellationToken cancellationToken)
    {
        return identityDbContext.UserRoles
            .Where(userRole => userRole.UserId == userId)
            .Join(
                TenantAdminRoles(),
                userRole => userRole.RoleId,
                role => role.Id,
                (_, _) => true)
            .AnyAsync(cancellationToken);
    }

    private Task<bool> TenantHasAnotherActiveAdminAsync(long removedUserId, long tenantId, CancellationToken cancellationToken)
    {
        return identityDbContext.UserRoles
            .Where(userRole => userRole.UserId != removedUserId)
            .Join(
                TenantAdminRoles(),
                userRole => userRole.RoleId,
                role => role.Id,
                (userRole, _) => userRole.UserId)
            .Join(
                identityDbContext.Users
                    .Where(user =>
                        user.TenantId == tenantId &&
                        (user.EmailConfirmed || user.AuthProvider != AuthProviders.Endatix))
                    .Where(AccountLock.NotDeactivated),
                userId => userId,
                user => user.Id,
                (_, _) => true)
            .AnyAsync(cancellationToken);
    }

    private IQueryable<AppRole> TenantAdminRoles()
    {
        var normalizedAdminRoleName = NormalizeRoleName(SystemRole.Admin.Name);

        // Only the built-in system row is Admin; a tenant role borrowing the name is not (see BuiltInAdminRoles).
        return identityDbContext.Roles.Where(role =>
            role.IsSystemDefined &&
            role.TenantId <= 0 &&
            (role.NormalizedName == normalizedAdminRoleName || role.Name == SystemRole.Admin.Name));
    }

    private async Task<Result> RemoveTenantAccessAsync(AppUser user, long tenantId, CancellationToken cancellationToken)
    {
        var userRoles = await identityDbContext.UserRoles
            .CurrentTenantRoleAssignments(identityDbContext.Roles, user.Id, tenantId)
            .ToListAsync(cancellationToken);
        identityDbContext.UserRoles.RemoveRange(userRoles);

        user.TenantId = 0;
        user.ConcurrencyStamp = Guid.NewGuid().ToString();
        await identityDbContext.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }


    private static string NormalizeRoleName(string roleName)
    {
        return roleName.Trim().ToUpperInvariant();
    }

    private async Task<IReadOnlyList<string>> GetAssignedRoleNamesAsync(long userId, CancellationToken cancellationToken)
    {
        return await identityDbContext.UserRoles
            .AsNoTracking()
            .Where(userRole => userRole.UserId == userId)
            .Join(
                identityDbContext.Roles.AsNoTracking(),
                userRole => userRole.RoleId,
                appRole => appRole.Id,
                (_, appRole) => appRole.Name)
            .Where(roleName => roleName != null)
            .Select(roleName => roleName!)
            .Distinct()
            .OrderBy(roleName => roleName)
            .ToListAsync(cancellationToken);
    }

    private IReadOnlyList<string> ReadExternalRoles(long userId, string? externalRolesJson)
    {
        if (string.IsNullOrWhiteSpace(externalRolesJson))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<string[]>(externalRolesJson)?
                .Where(role => !string.IsNullOrWhiteSpace(role))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(role => role)
                .ToList() ?? [];
        }
        catch (JsonException ex)
        {
            logger.LogWarning(
                ex,
                "Failed to deserialize external roles for user {UserId}. ExternalRolesJson: {ExternalRolesJson}",
                userId,
                externalRolesJson);

            return [];
        }
    }

    private static bool IsVerified(string authProvider, bool emailConfirmed)
    {
        return authProvider != AuthProviders.Endatix || emailConfirmed;
    }

    private static Result ToErrorResult(IdentityResult result)
    {
        return Result.Error(new ErrorList(result.Errors.Select(error => error.Description)));
    }
}

internal static class AppUserServiceQueryExtensions
{
    internal static IQueryable<IdentityUserRole<long>> CurrentTenantRoleAssignments(
        this IQueryable<IdentityUserRole<long>> userRoles,
        IQueryable<AppRole> roles,
        long userId,
        long tenantId)
    {
        return userRoles
            .Join(
                roles.Where(role =>
                    role.TenantId == tenantId ||
                    (role.IsSystemDefined && role.TenantId <= 0 && role.Name != SystemRole.PlatformAdmin.Name)),
                userRole => userRole.RoleId,
                role => role.Id,
                (userRole, _) => userRole)
            .Where(userRole => userRole.UserId == userId);
    }
}
