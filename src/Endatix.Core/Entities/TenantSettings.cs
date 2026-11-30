using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using Ardalis.GuardClauses;
using Endatix.Core.Abstractions;
using Endatix.Core.Abstractions.Authorization;
using Endatix.Core.Exceptions;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Entities;

/// <summary>
/// Represents tenant-specific configuration settings.
/// </summary>
public sealed class TenantSettings : IAggregateRoot, IWebHookOwner
{
    public const string DefaultRegistrationRole = "Respondent";

    /// <summary>Submission token lifetime of a new tenant, in hours.</summary>
    public const int DefaultSubmissionTokenExpiryHours = 24;

    private string? _slackSettingsJson;
    private SlackSettings? _slackSettings;
    private string? _webHookSettingsJson;
    private WebHookConfiguration? _webHookSettings;
    private string? _customExportsJson;
    private List<CustomExportConfiguration>? _customExports;
    private string? _allowedAuthProviderKeysJson;
    private List<string>? _allowedAuthProviderKeys;

    private TenantSettings() { } // For EF Core

    public TenantSettings(long tenantId, int? submissionTokenExpiryHours = DefaultSubmissionTokenExpiryHours, bool isSubmissionTokenValidAfterCompletion = false, string? slackSettingsJson = null, string? webHookSettingsJson = null, string? customExportsJson = null)
    {
        Guard.Against.NegativeOrZero(tenantId);

        TenantId = tenantId;
        SubmissionTokenExpiryHours = submissionTokenExpiryHours;
        IsSubmissionTokenValidAfterCompletion = isSubmissionTokenValidAfterCompletion;
        SlackSettingsJson = slackSettingsJson;
        DomainValidationException.ThrowIfError(WebHookConfiguration.RetiredKeyError(webHookSettingsJson), nameof(webHookSettingsJson));
        WebHookSettingsJson = webHookSettingsJson;
        CustomExportsJson = customExportsJson;
        RequireFolderAssignment = false;
        AllowSelfRegistration = false;
        DefaultRegistrationRoleName = DefaultRegistrationRole;
    }

    /// <summary>
    /// Gets the tenant identifier. This serves as the primary key.
    /// </summary>
    public long TenantId { get; private set; }

    /// <summary>Null uses the tenant default: suggest an edit for independent confirmation.</summary>
    public string? DraftReviewMode { get; private set; }

    /// <summary>Changes the policy for draft review preparation and acceptance.</summary>
    public void UpdateDraftReviewMode(string? mode)
    {
        DomainValidationException.ThrowIfError(DraftReviewPolicy.ModeError(mode), nameof(mode));
        DraftReviewMode = mode;
        ModifiedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Gets the submission token expiration time in hours.
    /// Null value indicates that tokens never expire.
    /// </summary>
    public int? SubmissionTokenExpiryHours { get; private set; }

    /// <summary>
    /// Gets a value indicating whether submission tokens remain valid after submission completion.
    /// When true, tokens can be used to access completed submissions.
    /// When false (default), tokens become invalid once a submission is marked as complete.
    /// </summary>
    public bool IsSubmissionTokenValidAfterCompletion { get; private set; }

    /// <summary>
    /// When true, forms and templates must be assigned to a folder on create/update.
    /// </summary>
    public bool RequireFolderAssignment { get; private set; }

    /// <summary>
    /// When true, anonymous users may self-register via the tenant short URL.
    /// </summary>
    public bool AllowSelfRegistration { get; private set; }

    /// <summary>
    /// JSON array of host auth provider keys allowed for self-registration. Empty means none.
    /// </summary>
    public string? AllowedAuthProviderKeysJson
    {
        get => _allowedAuthProviderKeysJson;
        private set
        {
            _allowedAuthProviderKeysJson = value;
            _allowedAuthProviderKeys = null;
        }
    }

    [NotMapped]
    public IReadOnlyList<string> AllowedAuthProviderKeys =>
        _allowedAuthProviderKeys ??= DeserializeAllowedAuthProviderKeys();

    /// <summary>
    /// Name of the role assigned on self-registration. Default <see cref="DefaultRegistrationRole"/>.
    /// <para>
    /// Held by name, not by foreign key, on purpose. Roles live in <c>AppIdentityDbContext</c> under
    /// the <c>identity</c> schema with its own migration history, so EF cannot model a relationship
    /// to them from here. More importantly, a role name does not identify one row: it resolves as
    /// <c>(name, TenantId)</c> falling back to the global system role (<c>TenantId &lt;= 0</c>), and a
    /// tenant-scoped copy can appear later. A key pinned at configuration time would keep pointing
    /// at the row that was current then, while every other lookup moved to the tenant's own copy.
    /// </para>
    /// <para>
    /// Consequence: this name is resolved late and is not guaranteed to match an existing role.
    /// <see cref="ValidateDefaultRegistrationRole"/> only rejects roles that must never be used;
    /// callers that persist a policy must check the name actually resolves for the tenant.
    /// </para>
    /// </summary>
    public string DefaultRegistrationRoleName { get; private set; } = DefaultRegistrationRole;

    public string? SlackSettingsJson
    {
        get => _slackSettingsJson;
        private set
        {
            _slackSettingsJson = value;
            _slackSettings = null; // Clear cached settings
        }
    }

    [NotMapped]
    public SlackSettings SlackSettings
    {
        get => _slackSettings ??= DeserializeSlackSettings();
    }

    public string? WebHookSettingsJson
    {
        get => _webHookSettingsJson;
        private set
        {
            _webHookSettingsJson = value;
            _webHookSettings = null; // Clear cached settings
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public string WebHookSigningJson { get; private set; } = "{}";

    [NotMapped, System.Text.Json.Serialization.JsonIgnore]
    public WebHookSigningState WebHookSigning => WebHookSigningState.Read(WebHookSigningJson);

    [System.ComponentModel.DataAnnotations.ConcurrencyCheck]
    public Guid WebHookVersion { get; private set; }

    public void UpdateWebHookSigning(string key, string protectedSecret, DateTimeOffset now)
    {
        WebHookSigningJson = WebHookSigning.Initialize(DeserializeWebHookSettings(), WebHookVersion).Enroll(key, protectedSecret, now);
        WebHookVersion = Guid.NewGuid();
    }

    [NotMapped]
    public WebHookConfiguration WebHookSettings
    {
        get => _webHookSettings ??= DeserializeWebHookSettings();
    }

    public string? CustomExportsJson
    {
        get => _customExportsJson;
        private set
        {
            _customExportsJson = value;
            _customExports = null; // Clear cached settings
        }
    }

    [NotMapped]
    public List<CustomExportConfiguration> CustomExports
    {
        get => _customExports ??= DeserializeCustomExports();
    }

    /// <summary>
    /// Gets the date and time when these settings were last modified.
    /// Useful for tracking configuration changes.
    /// </summary>
    public DateTime? ModifiedAt { get; private set; }

    // Navigation property
    public Tenant Tenant { get; private set; } = null!;

    /// <summary>
    /// Updates the submission token expiration time in hours.
    /// </summary>
    /// <param name="hours">The number of hours until expiration, or null for no expiration.</param>
    public void UpdateSubmissionTokenExpiry(int? hours)
    {
        if (hours.HasValue)
        {
            Guard.Against.NegativeOrZero(hours.Value);
        }

        SubmissionTokenExpiryHours = hours;
        ModifiedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Updates whether submission tokens remain valid after completion.
    /// </summary>
    /// <param name="isValid">True to allow token access after completion, false otherwise.</param>
    public void UpdateSubmissionTokenValidAfterCompletion(bool isValid)
    {
        IsSubmissionTokenValidAfterCompletion = isValid;
    }

    /// <summary>
    /// Updates the Slack integration settings.
    /// </summary>
    public void UpdateSlackSettings(SlackSettings settings)
    {
        _slackSettings = settings;
        SlackSettingsJson = JsonSerializer.Serialize(settings);
    }

    /// <summary>
    /// Updates the webhook configuration settings.
    /// </summary>
    /// <exception cref="ArgumentException">The settings use a retired event key.</exception>
    public void UpdateWebHookSettings(WebHookConfiguration settings)
    {
        DomainValidationException.ThrowIfError(WebHookConfiguration.RetiredKeyError(settings), nameof(settings));
        var before = DeserializeWebHookSettings();
        WebHookSigningJson = WebHookSigning.Initialize(before, WebHookVersion).Reconcile(before, settings);
        WebHookVersion = Guid.NewGuid();
        WebHookSettingsJson = JsonSerializer.Serialize(settings);
        ModifiedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Updates the custom export configurations.
    /// </summary>
    public void UpdateCustomExports(List<CustomExportConfiguration> exports)
    {
        _customExports = exports;
        CustomExportsJson = JsonSerializer.Serialize(exports);
    }

    /// <summary>
    /// Updates whether folder assignment is required for forms and templates.
    /// </summary>
    public void UpdateRequireFolderAssignment(bool require)
    {
        RequireFolderAssignment = require;
        ModifiedAt = DateTime.UtcNow;
    }

    public void UpdateSelfRegistrationPolicy(
        bool allowSelfRegistration,
        IReadOnlyList<string>? allowedAuthProviderKeys,
        string defaultRegistrationRoleName)
    {
        var roleName = defaultRegistrationRoleName.Trim();
        EnsureAllowedDefaultRegistrationRole(roleName);

        AllowSelfRegistration = allowSelfRegistration;
        DefaultRegistrationRoleName = roleName;
        var keys = (allowedAuthProviderKeys ?? [])
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => key.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        // Assign the JSON first: its setter clears the cache, so seed the cache afterwards.
        AllowedAuthProviderKeysJson = keys.Count == 0 ? null : JsonSerializer.Serialize(keys);
        _allowedAuthProviderKeys = keys;
        ModifiedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Policy check only — unknown names pass. Existence is the write boundary's job.
    /// </summary>
    public static Result ValidateDefaultRegistrationRole(string? roleName)
    {
        if (string.IsNullOrWhiteSpace(roleName))
        {
            return Rejected("A default self-registration role is required.");
        }

        var candidate = roleName.Trim();

        if (SystemRole.IsPlatformAdminRoleName(candidate))
        {
            return Rejected(
                $"'{candidate}' is a platform-scoped role and cannot be a tenant's self-registration default.");
        }

        if (string.Equals(candidate, SystemRole.Public.Name, StringComparison.OrdinalIgnoreCase))
        {
            return Rejected(
                $"'{candidate}' is the anonymous role and cannot be granted by self-registration.");
        }

        var systemRole = SystemRole.AllSystemRoles
            .FirstOrDefault(role => string.Equals(role.Name, candidate, StringComparison.OrdinalIgnoreCase));
        if (systemRole is not null && !systemRole.IsPersisted)
        {
            return Rejected(
                $"'{candidate}' is not a persisted role, so it cannot be assigned on self-registration. " +
                $"Use a persisted tenant role (default: {DefaultRegistrationRole}).");
        }

        return Result.Success();

        static Result Rejected(string message) => Result.Invalid(new ValidationError
        {
            Identifier = nameof(DefaultRegistrationRoleName),
            ErrorMessage = message
        });
    }

    private static void EnsureAllowedDefaultRegistrationRole(string? roleName)
    {
        var validation = ValidateDefaultRegistrationRole(roleName);
        if (validation.IsSuccess)
        {
            return;
        }

        throw new DomainValidationException(
            validation.ValidationErrors.First().ErrorMessage,
            nameof(roleName));
    }

    private List<string> DeserializeAllowedAuthProviderKeys()
    {
        if (string.IsNullOrEmpty(AllowedAuthProviderKeysJson))
        {
            return [];
        }

        return JsonSerializer.Deserialize<List<string>>(AllowedAuthProviderKeysJson) ?? [];
    }

    private SlackSettings DeserializeSlackSettings()
    {
        if (string.IsNullOrEmpty(SlackSettingsJson))
        {
            return new SlackSettings { Active = false };
        }

        return JsonSerializer.Deserialize<SlackSettings>(SlackSettingsJson) ??
               new SlackSettings { Active = false };
    }

    private WebHookConfiguration DeserializeWebHookSettings()
    {
        if (string.IsNullOrEmpty(WebHookSettingsJson))
        {
            return new WebHookConfiguration();
        }

        return JsonSerializer.Deserialize<WebHookConfiguration>(WebHookSettingsJson) ??
               new WebHookConfiguration();
    }

    private List<CustomExportConfiguration> DeserializeCustomExports()
    {
        if (string.IsNullOrEmpty(CustomExportsJson))
        {
            return new List<CustomExportConfiguration>();
        }

        return JsonSerializer.Deserialize<List<CustomExportConfiguration>>(CustomExportsJson) ??
               new List<CustomExportConfiguration>();
    }
}
