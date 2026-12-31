using System.ComponentModel.DataAnnotations.Schema;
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
public partial class Form : TenantEntity, IAggregateRoot, IHasFolder, IHasRevision, IHasVersion
{
    private readonly List<FormDefinition> _formDefinitions = [];
    private readonly List<FormDependency> _dependencies = [];
    private string? _webHookSettingsJson;
    private WebHookConfiguration? _webHookSettings;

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

    /// <summary>
    /// The optimistic concurrency token, 0 until the first update. Every save of a changed form advances it once
    /// (<c>AppDbContext</c>), so a save of a form read before another writer saved it, a publication's live commit
    /// included, is refused instead of writing back what it read.
    /// </summary>
    public long Version { get; }

#pragma warning disable S1144 // EF Core sets the foreign key when it loads the form; no code does.
    public long? ActiveDefinitionId { get; private set; }
#pragma warning restore S1144
    public FormDefinition? ActiveDefinition { get; private set; }

    public long? ThemeId { get; private set; }
    public Theme? Theme { get; private set; }

    /// <inheritdoc />
    public long? FolderId { get; private set; }
    public Folder? Folder { get; set; }

    public string? WebHookSettingsJson
    {
        get => _webHookSettingsJson;
        private set
        {
            _webHookSettingsJson = value;
            _webHookSettings = null; // Clear cached settings
        }
    }

    [NotMapped]
    public WebHookConfiguration WebHookSettings
    {
        get => _webHookSettings ??= DeserializeWebHookSettings();
    }

    public IReadOnlyCollection<FormDefinition> FormDefinitions => _formDefinitions.AsReadOnly();
    public IReadOnlyCollection<FormDependency> Dependencies => _dependencies.AsReadOnly();

    /// <summary>
    /// Points the form at a different definition row. Use this to activate a published version;
    /// do not use it to mutate JSON or draft status on the current active definition (see
    /// <see cref="UpdateActiveDefinitionSchema"/>). When the new reference is non-draft, raises
    /// <c>form.definition.updated</c> because the effective public schema changed. See <see cref="ReplaceActiveDefinition"/>
    /// for the never-published mark.
    /// </summary>
    public void SetActiveFormDefinition(FormDefinition formDefinition)
    {
        Guard.Against.Null(formDefinition);

        if (!_formDefinitions.Contains(formDefinition))
        {
            throw new InvalidOperationException("Cannot set a FormDefinition as active that doesn't belong to this form.");
        }

        if (ReferenceEquals(ActiveDefinition, formDefinition))
        {
            return;
        }

        ReplaceActiveDefinition(formDefinition);
        if (!formDefinition.IsDraft)
        {
            RaiseActiveDefinitionUpdated(formDefinition);
        }
    }

    // The one place the live version changes. A draft that is the first version, or takes over from a never-published
    // one, was never published either. Load ActiveDefinition before replacing a never-published one, or it keeps its mark.
    private void ReplaceActiveDefinition(FormDefinition next)
    {
        var replaced = ActiveDefinition;
        if (replaced?.HasNeverBeenPublished ?? (ActiveDefinitionId is null))
        {
            next.MarkNeverPublishedIfDraft();
        }

        if (!next.IsDraft)
        {
            replaced?.ClearNeverPublishedMark();
        }

        ActiveDefinition = next;
    }

    /// <summary>
    /// Adds a version. It goes live only when the form has no live version yet; <see cref="SetActiveFormDefinition"/>
    /// makes a later one live. The form may be loaded without its versions.
    /// </summary>
    public void AddFormDefinition(FormDefinition formDefinition, bool isActive = true)
    {
        _formDefinitions.Add(formDefinition);

        if (isActive && ActiveDefinition is null && ActiveDefinitionId is null)
        {
            SetActiveFormDefinition(formDefinition);
        }
    }

    /// <summary>Makes a freshly published version live without loading the earlier versions, and raises
    /// <c>form.definition.updated</c>.</summary>
    internal void Publish(FormDefinition published)
    {
        Guard.Against.Null(published);
        if (published.FormId != Id || published.TenantId != TenantId || !published.IsPublishedVersion ||
            published.Id != 0 || _formDefinitions.Contains(published))
        {
            throw new InvalidOperationException("Publication requires a new version of this form.");
        }

        _formDefinitions.Add(published);
        ReplaceActiveDefinition(published);
        RaiseActiveDefinitionUpdated(published);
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
        _webHookSettings = settings;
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
            foreach (var definition in _formDefinitions)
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
