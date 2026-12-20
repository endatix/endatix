using System.Diagnostics.CodeAnalysis;

namespace Endatix.Core.Abstractions.Authorization;

/// <summary>
/// Defines basic set of tenant level actions in the Endatix system to define the permission system.
/// Action names follow the pattern: {category}.{action}[.scope]
/// </summary>
public static class Actions
{
    /// <summary>
    /// Access-level permissions (not action based permissions)
    /// </summary>
    public static class Access
    {
        /// <summary>
        /// User is authenticated (signed in). Basic authentication level authorization.
        /// </summary>
        public const string Authenticated = "access.authenticated";

        /// <summary>
        /// User has access to the Hub application.
        /// </summary>
        public const string Hub = "access.apps.hub";

        /// <summary>
        /// User has private forms (not public) access.
        /// </summary>
        public static readonly string PrivateForms = Authenticated;
    }

    /// <summary>
    /// Platform-level permissions
    /// </summary>
    public static class Platform
    {
        public const string ManageTenants = "platform.tenants.manage";

        /// <summary>
        /// Reserved. Not enforced yet (assume uses PlatformAdmin + <c>act</c>). Seed with an AppIdentity
        /// migration (permission + RolePermissions); it is not in the original catalog seed.
        /// </summary>
        public const string AssumeTenants = "platform.tenants.assume";
        public const string ManageSettings = "platform.settings.manage";
        public const string ManageIntegrations = "platform.integrations.manage";

        /// <summary>
        /// Reserved. Catalog-seeded in RolesAndPermissions; not on a policy yet. Login-as-customer
        /// needs a later claim — do not treat this as assume-tenant. See ARCHITECTURE.md (JWT session).
        /// </summary>
        public const string ImpersonateUsers = "platform.users.impersonate";
        public const string ViewMetrics = "platform.metrics.view";
        public const string ViewLogs = "platform.logs.view";
        public const string ViewUsage = "platform.usage.view";
    }

    /// <summary>
    /// Tenant-level permissions
    /// </summary>
    public static class Tenant
    {
        public const string InviteUsers = "tenant.users.invite";

        public const string ViewUsers = "tenant.users.view";

        public const string ManageUsers = "tenant.users.manage";

        public const string ViewRoles = "tenant.roles.view";
        public const string ManageRoles = "tenant.roles.manage";
        public const string ViewSettings = "tenant.settings.view";
        public const string ManageSettings = "tenant.settings.manage";
        public const string ViewUsage = "tenant.usage.view";
    }

    /// <summary>
    /// Form management permissions
    /// </summary>
    public static class Forms
    {
        public const string View = "forms.view";
        public const string Create = "forms.create";
        public const string Edit = "forms.edit";
        /// <summary>Start and follow publication of a form draft.</summary>
        [SuppressMessage("Style", "IDE1006:Naming Styles", Justification = "Matches its siblings' PascalCase; the class-wide rename is endatix/endatix#2120.")]
        public const string Publish = "forms.publish";
        public const string Delete = "forms.delete";
        public const string Test = "forms.test";
    }

    /// <summary>
    /// Survey folder taxonomy (management; list/read uses forms.view for Hub navigation).
    /// </summary>
    public static class Folders
    {
        public const string Manage = "folders.manage";

        public const string Unlock = "folders.unlock";
    }

    /// <summary>
    /// Template management permissions
    /// </summary>
    public static class Templates
    {
        public const string View = "templates.view";
        public const string Create = "templates.create";
        public const string Edit = "templates.edit";
        public const string Delete = "templates.delete";
    }

    /// <summary>
    /// Theme management permissions
    /// </summary>
    public static class Themes
    {
        public const string View = "themes.view";
        public const string Create = "themes.create";
        public const string Edit = "themes.edit";
        public const string Delete = "themes.delete";
    }

    /// <summary>
    /// Submission management permissions
    /// </summary>
    public static class Submissions
    {
        public const string View = "submissions.view";
        public const string Create = "submissions.create";
        public const string Edit = "submissions.edit";
        public const string Delete = "submissions.delete";
        public const string Export = "submissions.export";

        // Create submissions on behalf of other users, used for pre-filling submissions.
        public const string CreateOnBehalf = "submissions.create.onbehalf";

        // Ownership-based permissions
        public const string DeleteOwned = "submissions.delete.owned";
    }

    /// <summary>
    /// Background job permissions
    /// </summary>
    public static class Jobs
    {
        /// <summary>
        /// Read the state of a background job belonging to the tenant. Reporting on a job says only
        /// how far the work got; whatever the job produced is reached through the endpoint that owns
        /// that output and carries its own permission.
        /// </summary>
        public const string View = "jobs.view";

        /// <summary>
        /// Stop a job that has not finished.
        /// </summary>
        /// <remarks>
        /// Cancelling is the only transition a user drives: every other one — claim, heartbeat,
        /// progress, completion, failure, retry, expiry — belongs to the runner or the sweeper, and
        /// the payload is immutable once written. That is why the category has no edit or delete
        /// action to go with these two: a job is a queue entry the system owns, not a document.
        /// </remarks>
        public const string Cancel = "jobs.cancel";
    }

    /// <summary>
    /// Question management permissions
    /// </summary>
    public static class Questions
    {
        public const string View = "questions.view";
        public const string Create = "questions.create";
        public const string Edit = "questions.edit";
        public const string Delete = "questions.delete";
    }
}
