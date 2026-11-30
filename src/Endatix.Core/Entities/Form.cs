using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Ardalis.GuardClauses;
using Endatix.Core.Abstractions;
using Endatix.Core.Events;
using Endatix.Core.Exceptions;
using Endatix.Core.Infrastructure.Domain;

namespace Endatix.Core.Entities;

/// <summary>
/// Forms are main entities in the Endatix platform. They are used to create and manage forms, surveys or questionnaires that can be used to collect data from users.
/// </summary>
public partial class Form : TenantEntity, IAggregateRoot, IHasFolder, IHasRevision, IWebHookOwner
{
    private readonly List<FormDefinition> _formDefinitions = [];
    private readonly List<FormDependency> _dependencies = [];

    private Form() { } // For EF Core

    private Form(FormCreateArgs args) : base(RequireArgs(args).TenantId)
    {
        Guard.Against.NullOrEmpty(args.Name, message: "Form name cannot be null.");
        SubmissionGuards.AgainstInvalidSubmissionTokenExpiry(args.SubmissionTokenExpiryHours);

        Name = args.Name;
        Description = args.Description;
        IsEnabled = args.IsEnabled;
        IsPublic = args.IsPublic;
        LimitOnePerUser = !args.IsPublic && args.LimitOnePerUser;
        SubmissionTokenExpiryHours = args.SubmissionTokenExpiryHours;
        Metadata = args.Metadata;
        DomainValidationException.ThrowIfError(WebHookConfiguration.RetiredKeyError(args.WebHookSettingsJson), nameof(args));
        WebHookSettingsJson = args.WebHookSettingsJson;
        FolderId = args.FolderId;
    }

    private Form(long id, FormCreateArgs args) : this(args)
    {
        Guard.Against.NegativeOrZero(id);
        Id = id;
    }

    private static FormCreateArgs RequireArgs(FormCreateArgs args)
    {
        Guard.Against.Null(args);
        return args;
    }

    /// <summary>Normal path. Id stays 0 until EF OnAdd stamps the snowflake.</summary>
    public static Form Create(FormCreateArgs args)
    {
        Guard.Against.Null(args);
        return new Form(args);
    }

    /// <summary>Explicit Id for tests, imports, seeding. Must be positive.</summary>
    public static Form Create(long id, FormCreateArgs args)
    {
        Guard.Against.Null(args);
        return new Form(id, args);
    }

    /// <summary>Read-only draft owner projection available before later form-setting migrations are installed.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0007")]
    public static System.Linq.Expressions.Expression<Func<Form, Form>> DraftOwnerProjection { get; } =
        form => new Form(form.Id, new FormCreateArgs(form.TenantId, form.Name))
        {
            ActiveDefinitionId = form.ActiveDefinitionId,
            ActiveDefinition = form.ActiveDefinition
        };

    public string Name { get; set; } = null!;
    public string? Description { get; set; }
    public bool IsEnabled { get; set; }
    public bool IsPublic { get; set; }
    public bool LimitOnePerUser { get; set; }

    /// <summary>
    /// Optional per-form override for submission resume-token TTL in hours.
    /// <c>null</c> means inherit <see cref="TenantSettings.SubmissionTokenExpiryHours"/>.
    /// </summary>
    public int? SubmissionTokenExpiryHours { get; private set; }

    public string? Metadata { get; set; }

    /// <summary>
    /// Monotonic aggregate revision, bumped on each business mutation. Distinct from form-definition
    /// versioning (<see cref="FormDefinitions"/>): it advances on every state change (rename, enable
    /// toggle, folder move, …), not only schema edits. Carried in integration event payloads so an
    /// order-sensitive consumer (e.g. a future audit log) can reconstruct order or detect gaps.
    /// Increment wiring lands with the event-raising work (Phase 5).
    /// </summary>
    public long Revision { get; private set; } = 1;

    public long? ActiveDefinitionId { get; private set; }
    /// <summary>The loaded active definition, if it belongs to this form and tenant.</summary>
    public FormDefinition? ActiveDefinition
    {
        // A worker can load the navigation without an ambient tenant. Never use
        // another tenant's document as the live survey or an unchanged publish.
        get => field?.SelectedBy(this);
        private set;
    }

    public long? ThemeId { get; private set; }
    public Theme? Theme { get; private set; }

    /// <inheritdoc />
    public long? FolderId { get; private set; }
    public Folder? Folder { get; set; }

    public string? WebHookSettingsJson
    {
        get;
        private set
        {
            field = value;
            WebHookSettings = null; // Clear cached settings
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
    [AllowNull]
    public WebHookConfiguration WebHookSettings
    {
        get => field ??= DeserializeWebHookSettings(); private set;
    }

    public IReadOnlyCollection<FormDefinition> FormDefinitions => _formDefinitions.AsReadOnly();
    public IReadOnlyCollection<FormDependency> Dependencies => _dependencies.AsReadOnly();

    /// <summary>
    /// Points the form at a different definition row. Use this to activate a published version;
    /// do not use it to mutate JSON or draft status on the current active definition (see
    /// <see cref="UpdateActiveDefinitionSchema"/>). When the new reference is non-draft, raises
    /// <c>form.definition.updated</c> because the effective public schema changed.
    /// </summary>
    public void SetActiveFormDefinition(FormDefinition formDefinition)
    {
        Guard.Against.Null(formDefinition);

        if (!formDefinition.BelongsTo(Id, TenantId) || !_formDefinitions.Contains(formDefinition))
        {
            throw new InvalidOperationException("Cannot set a FormDefinition as active that doesn't belong to this form.");
        }

        if (ReferenceEquals(ActiveDefinition, formDefinition))
        {
            return;
        }

        PointTo(formDefinition);

        if (!formDefinition.IsDraft)
        {
            RaiseActiveDefinitionUpdated(formDefinition);
        }
    }

    public void AddFormDefinition(FormDefinition formDefinition, bool isActive = true)
    {
        Guard.Against.Null(formDefinition);
        formDefinition.AttachTo(this);
        _formDefinitions.Add(formDefinition);

        if (isActive && !formDefinition.IsDraft && _formDefinitions.Count == 1)
        {
            var firstDefinition = ActiveDefinitionId is null && ActiveDefinition is null;
            SetActiveFormDefinition(formDefinition);
            if (firstDefinition)
            {
                formDefinition.NumberInitialVersion();
            }
        }
    }

    /// <summary>Activates a freshly published definition without loading the previous versions.</summary>
    public void Publish(FormDefinition published, string? note)
    {
        Guard.Against.Null(published);
        if (!published.BelongsTo(Id, TenantId) ||
            published.PublishedFromDraftVersion is null || published.Id != 0 || _formDefinitions.Contains(published))
        {
            throw new InvalidOperationException("Publication requires a new version of this form.");
        }

        published.AttachTo(this);
        _formDefinitions.Add(published);
        PointTo(published);
        RegisterRevisedDomainEvent(() => new FormDefinitionUpdatedEvent(this, published, note));
    }

    private void PointTo(FormDefinition definition)
    {
        ActiveDefinitionId = definition.Id == 0 ? null : definition.Id;
        ActiveDefinition = definition;
    }

    /// <inheritdoc />
    public bool CanMoveToFolder(long? folderId) => !IsDeleted;

    /// <inheritdoc />
    public bool MoveToFolder(long? folderId)
    {
        if (!CanMoveToFolder(folderId))
        {
            return false;
        }

        FolderId = folderId;
        return true;
    }

    /// <inheritdoc />
    public bool ClearFolder() => MoveToFolder(null);

    public void SetTheme(Theme? theme)
    {
        Theme = theme;
        ThemeId = theme?.Id;
    }

    /// <summary>Advances the aggregate revision. Call from domain mutations that raise integration events.</summary>
    public void IncrementRevision() => Revision++;

    /// <summary>
    /// Raises the <c>form.created</c> integration event (captured to the outbox → webhook). Call once after the
    /// form and its active definition are set up, before saving. Creation is revision 1, so this does not bump.
    /// </summary>
    public void RaiseCreated() => RegisterDomainEvent(new FormCreatedEvent(this));

    /// <summary>
    /// Mutates the current active definition's JSON and/or draft status in place. This is the only
    /// path for schema edits on the active row. When the JSON changes or a draft is published, raises
    /// <c>form.definition.updated</c> for reporting schema compilation.
    /// </summary>
    public void UpdateActiveDefinitionSchema(string? jsonData, bool? isDraft = null)
    {
        Guard.Against.Null(ActiveDefinition);

        var wasDraft = ActiveDefinition.IsDraft;
        var schemaChanged = jsonData is not null
            && !string.Equals(ActiveDefinition.JsonData, jsonData, StringComparison.Ordinal);

        ActiveDefinition.UpdateSchema(jsonData);
        ActiveDefinition.UpdateDraftStatus(isDraft);

        var publishedFromDraft = wasDraft && !ActiveDefinition.IsDraft;

        if (!ActiveDefinition.IsDraft && (schemaChanged || publishedFromDraft))
        {
            RaiseActiveDefinitionUpdated(ActiveDefinition);
        }
    }

    /// <summary>
    /// Updates the editable form details, bumps the revision and raises the <c>form.updated</c> integration
    /// event (captured to the outbox → webhook) in a single step — so a caller can't mutate the form and forget
    /// the revision bump/event. The enabled-state change has its own method and event (see <see cref="SetEnabled"/>).
    /// </summary>
    public void UpdateDetails(
        string name,
        string? description,
        bool isPublic,
        bool limitOnePerUser,
        string? metadata,
        int? submissionTokenExpiryHours = null)
    {
        Guard.Against.NullOrEmpty(name, message: "Form name cannot be null.");
        SubmissionGuards.AgainstInvalidSubmissionTokenExpiry(submissionTokenExpiryHours);

        Name = name;
        Description = description;
        IsPublic = isPublic;
        LimitOnePerUser = limitOnePerUser;
        Metadata = metadata;
        SubmissionTokenExpiryHours = submissionTokenExpiryHours;
        RegisterRevisedDomainEvent(() => new FormUpdatedEvent(this));
    }

    /// <summary>
    /// Sets the enabled state. On an actual change it bumps the revision and raises
    /// <c>form.enabled_state_changed</c>; when the value is unchanged it is a no-op (no event).
    /// </summary>
    public void SetEnabled(bool isEnabled)
    {
        if (IsEnabled == isEnabled)
        {
            return;
        }

        IsEnabled = isEnabled;
        RegisterRevisedDomainEvent(() => new FormEnabledStateChangedEvent(this, isEnabled));
    }

    private void RegisterRevisedDomainEvent(Func<DomainEventBase> eventFactory)
    {
        IncrementRevision();
        RegisterDomainEvent(eventFactory());
    }

    private void RaiseActiveDefinitionUpdated(FormDefinition formDefinition) =>
        RegisterRevisedDomainEvent(() => new FormDefinitionUpdatedEvent(this, formDefinition));

    /// <summary>
    /// Updates the webhook configuration settings for this form.
    /// </summary>
    /// <exception cref="ArgumentException">The settings use a retired event key.</exception>
    public void UpdateWebHookSettings(WebHookConfiguration? settings)
    {
        DomainValidationException.ThrowIfError(WebHookConfiguration.RetiredKeyError(settings), nameof(settings));
        var before = DeserializeWebHookSettings();
        WebHookSigningJson = WebHookSigning.Initialize(before, WebHookVersion).Reconcile(before, settings);
        WebHookVersion = Guid.NewGuid();
        WebHookSettingsJson = settings != null ? JsonSerializer.Serialize(settings) : null;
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

    /// <summary>
    /// Soft-deletes the form, and the definitions and submissions loaded with it, and raises
    /// <see cref="FormDeletedEvent"/>. It reaches only what is loaded: <c>DeleteFormHandler</c> deletes all of a form's
    /// submissions by form, through <c>IFormsRepository.DeleteSubmissionsAsync</c>.
    /// </summary>
    public override void Delete()
    {
        if (!IsDeleted)
        {
            // Only the definitions loaded with the form.
            foreach (var definition in _formDefinitions.Where(row => row.Number is null && row.PublishedFromDraftVersion is null))
            {
                definition.Delete();
            }

            _dependencies.Clear();

            // Delete the form itself
            base.Delete();

            RegisterRevisedDomainEvent(() => new FormDeletedEvent(this));
        }
    }
}
