using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Paging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity.ListRoles;

namespace Endatix.Core.Abstractions;

/// <summary>
/// Service contract for user role management operations.
/// </summary>
public interface IRoleManagementService
{
    /// <summary>
    /// Assigns a role to a user in the current tenant context.
    /// </summary>
    /// <param name="userId">The ID of the user.</param>
    /// <param name="roleName">The name of the role to assign.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Result indicating success or failure.</returns>
    Task<Result> AssignRoleToUserAsync(long userId, string roleName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a role from a user.
    /// </summary>
    /// <param name="userId">The ID of the user.</param>
    /// <param name="roleName">The name of the role to remove.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Result indicating success or failure.</returns>
    Task<Result> RemoveRoleFromUserAsync(long userId, string roleName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces a user's editable tenant roles with the provided role set.
    /// </summary>
    /// <param name="userId">The ID of the user.</param>
    /// <param name="roleNames">The full role set to assign.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Result indicating success or failure.</returns>
    Task<Result> ReplaceRolesForUserAsync(long userId, IReadOnlyList<string> roleNames, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks that the current user holds every permission the named roles carry, so they may hand them out.
    /// Admin holds all; unknown role names are left to the caller's own existence check.
    /// </summary>
    /// <param name="roleNames">The roles about to be granted.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success, or Forbidden when a role exceeds the current user's access.</returns>
    Task<Result> EnsureCurrentUserCanGrantRolesAsync(IReadOnlyList<string> roleNames, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks that the current user may change a user who holds the roles named: only a platform administrator may
    /// change a user who holds the platform administrator role. Any other user passes.
    /// </summary>
    /// <param name="userRoleNames">The roles the user being changed holds.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success, or Forbidden when the user is a platform administrator and the current user is not.</returns>
    Task<Result> EnsureCurrentUserCanModifyPlatformAdminUserAsync(
        IReadOnlyList<string> userRoleNames,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Grants the platform administrator role to a user.
    /// </summary>
    /// <param name="userId">The ID of the user.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Result indicating success or failure.</returns>
    Task<Result> GrantPlatformAdminAsync(long userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes the platform administrator role from a user.
    /// </summary>
    /// <param name="userId">The ID of the user.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Result indicating success or failure.</returns>
    Task<Result> RevokePlatformAdminAsync(long userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets all roles assigned to a user.
    /// </summary>
    /// <param name="userId">The ID of the user.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Result containing the list of role names.</returns>
    Task<Result<IList<string>>> GetUserRolesAsync(long userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new role with the specified permissions for the current tenant.
    /// </summary>
    /// <param name="name">The name of the role.</param>
    /// <param name="description">The description of the role.</param>
    /// <param name="permissionNames">The list of permission names to assign to the role.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Result containing the ID of the created role.</returns>
    Task<Result<string>> CreateRoleAsync(string name, string? description, List<string> permissionNames, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a role for the current tenant.
    /// </summary>
    /// <param name="roleName">The name of the role to delete.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A Result indicating success or failure.</returns>
    Task<Result> DeleteRoleAsync(string roleName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists roles visible in the current tenant context with paging, optional role type filtering, and sort.
    /// </summary>
    /// <param name="paging">Page, page size and free-text search, already normalized.</param>
    /// <param name="criteria">Role type filter and sort.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    Task<Result<Paged<RoleListItem>>> ListRolesAsync(
        SearchablePageRequest paging,
        RoleListCriteria criteria,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns requested role names that are not assignable in the current tenant.
    /// Looks up each name directly; does not depend on list paging.
    /// </summary>
    Task<Result<IReadOnlyList<string>>> GetMissingAssignableRoleNamesAsync(
        IReadOnlyList<string> roleNames,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns requested role names that are not assignable in <paramref name="tenantId"/>.
    /// Use when there is no ambient tenant context, such as anonymous self-registration.
    /// </summary>
    Task<Result<IReadOnlyList<string>>> GetMissingAssignableRoleNamesAsync(
        IReadOnlyList<string> roleNames,
        long tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists active permissions available for custom roles.
    /// </summary>
    Task<Result<IReadOnlyList<PermissionListItem>>> ListPermissionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates a tenant role description and permission set.
    /// </summary>
    Task<Result<string>> UpdateRoleAsync(
        string roleName,
        string? description,
        List<string> permissionNames,
        CancellationToken cancellationToken = default);
}
