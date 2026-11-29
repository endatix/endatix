using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.Versioning;

namespace Endatix.Core.Entities;

/// <summary>A publication checks and commits the survey as it was when requested.</summary>
[Experimental("ENDATIX0009")]
public sealed class FormPublication : TenantEntity
{
    private FormPublication() { }

    /// <summary>Copy one admitted draft, its warning acknowledgements and the requesting actor.</summary>
    public FormPublication(PublicationRequester requester, FormDraft draft, PublicationOptions options)
        : base(requester.TenantId)
    {
        options.Validate();
        if (requester.FormId != draft.FormId || requester.TenantId != draft.TenantId)
        {
            throw new ArgumentException("The draft must belong to the requested form.", nameof(draft));
        }
        FormId = requester.FormId;
        Mode = options.Mode;
        CheckAttempt = options.CheckAttempt;
        BaselineToken = options.BaselineToken;
        DraftVersion = draft.Version;
        JsonData = draft.JsonData;
        ContentHash = draft.ContentHash;
        Note = options.Note;
        AcknowledgedFindings = JsonSerializer.Serialize(options.AcknowledgedFindings);
        RequestedBy = requester.Actor with { };
        RequestedAt = DateTime.UtcNow;
    }

    /// <summary>Form on which the caller requested publication.</summary>
    public long FormId { get; private set; }
    /// <summary>Check operations stop before the live commit.</summary>
    public string Mode { get; private set; } = "publish";
    /// <summary>Admission order of check runs for the same observation, independent of worker clocks.</summary>
    public long? CheckAttempt { get; private set; }
    /// <summary>Identity of the observed legacy projection, for version zero.</summary>
    public string? BaselineToken { get; private set; }
    /// <summary>ETag version copied from the editable head.</summary>
    public long DraftVersion { get; private set; }
    /// <summary>Exact survey text; a later draft save does not replace it.</summary>
    public string JsonData { get; private set; } = null!;
    /// <summary>Canonical hash at admission.</summary>
    public string ContentHash { get; private set; } = null!;
    /// <summary>JSON array of the warning keys acknowledged at admission.</summary>
    public string AcknowledgedFindings { get; private set; } = null!;
    /// <summary>Optional changelog entry for the published version.</summary>
    public string? Note { get; private set; }
    /// <summary>Actor whose permission authorized the request.</summary>
    public Actor RequestedBy { get; private set; } = null!;
    /// <summary>Persisted stage; compare-and-set token for duplicate deliveries.</summary>
    public string Status { get; private set; } = "queued";
    /// <summary>Frozen-document check report, when there are findings.</summary>
    public string? FindingsJson { get; private set; }
    /// <summary>Author-written diagnostic suitable for a form editor.</summary>
    public string? FailureReason { get; private set; }
    /// <summary>Published or unchanged once the commit has succeeded.</summary>
    public string? Outcome { get; private set; }
    /// <summary>Live definition identified by the commit.</summary>
    public long? DefinitionId { get; private set; }
    /// <summary>Published ordinal of that definition.</summary>
    public int? DefinitionNumber { get; private set; }
    /// <summary>UTC time the caller requested publication.</summary>
    public DateTime RequestedAt { get; private set; }
    /// <summary>UTC time the live definition was determined.</summary>
    public DateTime? CommittedAt { get; private set; }
    /// <summary>UTC terminal time; null holds the one-unfinished-publication slot.</summary>
    public DateTime? CompletedAt { get; private set; }

    /// <summary>Claim the frozen copy for checking.</summary>
    public void BeginCheck() => Move("queued", "checking");

    /// <summary>Refuse blockers and unacknowledged warnings, retaining the entire report.</summary>
    public void FinishCheck(FormCheckReport report)
    {
        var accepted = JsonSerializer.Deserialize<HashSet<string>>(AcknowledgedFindings)!;
        var refuse = report.Findings.Any(f => f.Blocking || (Mode == "publish" && f.RequiresAck && !accepted.Contains(f.Key)));
        var next = Mode == "check" ? "checked" : "committing";
        Move("checking", refuse ? "refused" : next);
        FindingsJson = Mode == "check" || report.Findings.Count > 0
            ? JsonSerializer.Serialize(report with { BaselineToken = BaselineToken }) : null;
        CompletedAt = Status == "committing" ? null : DateTime.UtcNow;
    }

    /// <summary>Create an immutable version and raise the pointer-change event on its form.</summary>
    public FormDefinition Publish(Form form, int number)
    {
        if (Status != "committing" || form.Id != FormId || form.TenantId != TenantId)
        {
            throw new InvalidOperationException("Only a checked publication can commit to its own form.");
        }
        var draft = new PublishedDraft(number, DraftVersion, JsonData, ContentHash);
        var definition = FormDefinition.FromDraft(form, draft, new ContentVersionStamp(DateTime.UtcNow, RequestedBy.UserId));
        form.Publish(definition, Note);
        return definition;
    }

    /// <summary>Record the selected definition. Take it from the observed form's
    /// <see cref="Form.ActiveDefinition"/> or pass the form to <see cref="RecordActiveCommit"/>.</summary>
    public void RecordCommit(FormDefinition definition, int number, bool unchanged)
    {
        if (definition.AttachedOwner?.ActiveDefinition != definition)
        {
            throw new InvalidOperationException("A receipt requires the selected live definition.");
        }
        RecordDefinition(definition, number, unchanged);
    }

    /// <summary>Record the live selection on the form observed by the committing transaction.</summary>
    public void RecordActiveCommit(Form form, int number, bool unchanged)
    {
        if (form.Id != FormId || form.TenantId != TenantId || form.ActiveDefinition is not { } definition)
        {
            throw new InvalidOperationException("The publication has no matching live definition.");
        }
        RecordDefinition(definition, number, unchanged);
    }

    private void RecordDefinition(FormDefinition definition, int number, bool unchanged)
    {
        if (definition.Id <= 0 || definition.IsDeleted || !definition.BelongsTo(FormId, TenantId))
        {
            throw new InvalidOperationException("A publication can only record a saved definition of its own form.");
        }
        Move("committing", "published");
        DefinitionId = definition.Id;
        DefinitionNumber = number;
        Outcome = unchanged ? "unchanged" : "published";
        CommittedAt = DateTime.UtcNow;
    }

    /// <summary>Release the form once post-commit processing finishes.</summary>
    public void Complete()
    {
        Move("published", "completed");
        CompletedAt = DateTime.UtcNow;
    }

    /// <summary>Release a failed operation without losing an earlier commit's facts.</summary>
    public void Fail() => Fail("Publication could not finish. Check the current live version before trying again.");

    /// <summary>Operator action required before another version can be assigned to this form.</summary>
    public const string NUMBER_RECONCILIATION_REQUIRED = "Conflicting published version numbers require reconciliation before this form can be read or published.";

    /// <summary>Stop a publication whose form acquired conflicting durable number claims after admission.</summary>
    public void FailNumberReconciliation() => Fail(NUMBER_RECONCILIATION_REQUIRED);

    private void Fail(string reason)
    {
        if (CompletedAt.HasValue)
        {
            return;
        }
        Status = "failed";
        FailureReason = reason;
        CompletedAt = DateTime.UtcNow;
    }

    /// <summary>Project public operation facts without the frozen survey or internal metadata.</summary>
    public PublicationView View() => new(Id, FormId, DraftVersion, Status, DateTime.SpecifyKind(RequestedAt, DateTimeKind.Utc), Utc(CommittedAt), Utc(CompletedAt),
        DefinitionId, DefinitionNumber, Outcome, FindingsJson is null ? null : JsonSerializer.Deserialize<FormCheckReport>(FindingsJson), FailureReason)
    { Mode = Mode, BaselineToken = BaselineToken };

    // SQL Server datetime2 preserves the clock value but not DateTime.Kind.
    private static DateTime? Utc(DateTime? value) => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : null;

    private void Move(string expected, string next)
    {
        if (Status != expected)
        {
            throw new InvalidOperationException("Unexpected publication stage.");
        }
        Status = next;
    }
}

/// <summary>Choices fixed by the request before any background work starts.</summary>
[Experimental("ENDATIX0009")]
public sealed record PublicationOptions(string Policy, string? Note, string[] AcknowledgedFindings)
{
    /// <summary>Server-assigned sequence within a check observation.</summary>
    public long? CheckAttempt { get; init; }
    /// <summary>Either publish (the original behavior) or check.</summary>
    public string Mode { get; init; } = "publish";
    /// <summary>Baseline verified at admission for a projected draft.</summary>
    public string? BaselineToken { get; init; }

    internal void Validate()
    {
        if (Policy != "keep_all" || Mode is not ("publish" or "check"))
        {
            throw new ArgumentException("Use keep_all and a supported publication mode.");
        }
    }
}

/// <summary>Authenticated tenant, form and requesting actor at admission.</summary>
[Experimental("ENDATIX0009")]
public sealed record PublicationRequester(long TenantId, long FormId, Actor Actor);

/// <summary>Operation returned by both start and poll; times are UTC.</summary>
[Experimental("ENDATIX0009")]
public sealed record PublicationView(long Id, long FormId, long DraftVersion, string Status,
    DateTime RequestedAt, DateTime? CommittedAt, DateTime? CompletedAt, long? DefinitionId,
    int? DefinitionNumber, string? Outcome, FormCheckReport? Findings, string? FailureReason)
{
    /// <summary>Historical operations are publications.</summary>
    public string Mode { get; init; } = "publish";
    /// <summary>Identifies the version-zero observation when recorded.</summary>
    public string? BaselineToken { get; init; }
}
