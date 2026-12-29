using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Endatix.Core.Abstractions;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Core.Versioning;

namespace Endatix.Core.Entities;

/// <summary>A publication checks and commits the survey as it was when requested. A check run stops before the commit.</summary>
/// <remarks>Stages: queued, checking, then checked (check run), refused, or committing; committing goes to published and completed.
/// Any unfinished stage can end failed. <see cref="CompletedAt"/> null holds the form's one unfinished publication.</remarks>
[Experimental("ENDATIX0009")]
public sealed class FormPublication : TenantEntity
{
    /// <summary>Publish mode: check, then commit a new live version.</summary>
    public const string PUBLISH = "publish";
    /// <summary>Check mode: run the publication checks and stop.</summary>
    public const string CHECK = "check";

    /// <summary>The most warning acknowledgements one publish request can carry. A check that raises more blocks instead,
    /// so a publish request never has to send more proofs than it may.</summary>
    public const int MAX_ACKNOWLEDGEMENTS = 500;

    /// <summary>The longest finding key a publish request can acknowledge. A warning with a longer key blocks instead.</summary>
    public const int MAX_ACKNOWLEDGED_KEY_LENGTH = 4000;

    private const string QUEUED = "queued";
    private const string CHECKING = "checking";
    private const string COMMITTING = "committing";
    private const string PUBLISHED = "published";

    private FormPublication() { }

    /// <summary>Freeze one admitted draft, its warning acknowledgements and the requesting actor.</summary>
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
        AcknowledgedFindingProofsJson = options.AcknowledgedFindingProofs is { } proofs ? JsonSerializer.Serialize(proofs) : null;
        RequestedBy = requester.Actor with { };
        RequestedAt = DateTime.UtcNow;
    }

    /// <summary>Form on which the caller requested publication.</summary>
    public long FormId { get; private set; }
    /// <summary>Check operations stop before the live commit.</summary>
    public string Mode { get; private set; } = PUBLISH;
    /// <summary>Admission order of check runs for the same observation, independent of worker clocks.</summary>
    public long? CheckAttempt { get; private set; }
    /// <summary>Identity of the observed live projection, for version zero.</summary>
    public string? BaselineToken { get; private set; }
    /// <summary>ETag version copied from the editable head.</summary>
    public long DraftVersion { get; private set; }
    /// <summary>Exact survey text; a later draft save does not replace it.</summary>
    public string JsonData { get; private set; } = null!;
    /// <summary>Canonical hash at admission.</summary>
    public string ContentHash { get; private set; } = null!;
    /// <summary>The exact individual proof pairs supplied at admission, in request order.</summary>
    public string? AcknowledgedFindingProofsJson { get; private set; }
    /// <summary>The consent policy used by the persisted final check. Null identifies an older decision.</summary>
    public int? CheckedConsentVersion { get; private set; }
    /// <summary>Optional changelog entry for the published version.</summary>
    public string? Note { get; private set; }
    /// <summary>Actor whose permission authorized the request.</summary>
    public Actor RequestedBy { get; private set; } = null!;
    /// <summary>Persisted stage; compare-and-set token for duplicate deliveries.</summary>
    public string Status { get; private set; } = QUEUED;
    /// <summary>Frozen-document check report, when there are findings.</summary>
    public string? FindingsJson { get; private set; }
    /// <summary>Author-written diagnostic suitable for a form editor.</summary>
    public string? FailureReason { get; private set; }
    /// <summary>Published or unchanged once the commit has succeeded.</summary>
    public string? Outcome { get; private set; }
    /// <summary>Live definition identified by the commit.</summary>
    public long? DefinitionId { get; private set; }
    /// <summary>That definition's number.</summary>
    public long? DefinitionNumber { get; private set; }
    /// <summary>UTC time the caller requested publication.</summary>
    public DateTime RequestedAt { get; private set; }
    /// <summary>UTC time the live definition was determined.</summary>
    public DateTime? CommittedAt { get; private set; }
    /// <summary>UTC terminal time; null holds the one-unfinished-publication slot.</summary>
    public DateTime? CompletedAt { get; private set; }

    /// <summary>Claim the frozen copy for checking.</summary>
    public void BeginCheck() => Move(QUEUED, CHECKING);

    /// <summary>Refuse blockers and unacknowledged warnings, retaining the entire report.</summary>
    public void FinishCheck(FormCheckReport report)
    {
        var next = Mode == CHECK ? "checked" : COMMITTING;
        Move(CHECKING, IsRefused(report) ? "refused" : next);
        CheckedConsentVersion = report.ConsentPolicyVersion;
        StoreReport(report);
    }

    /// <summary>Issue review tokens after the complete publication check has been aggregated.</summary>
    public FormCheckReport WithReviewTokens(FormCheckReport report, ReadOnlySpan<byte> signingKey) =>
        PublicationWarningReview.Issue(this, report, signingKey);

    /// <summary>Verify the persisted decision again immediately before a possible live write.</summary>
    public bool HasCheckedWarningConsent()
    {
        if (CheckedConsentVersion != PublicationWarningReview.VERSION)
        {
            return false;
        }
        if (FindingsJson is null)
        {
            return true;
        }
        var report = StoredReport();
        return report is not null && report.DraftVersion == DraftVersion.ToString(CultureInfo.InvariantCulture) &&
            report.ContentHash == ContentHash && report.BaselineToken == BaselineToken && !IsRefused(report);
    }

    /// <summary>Close a committing decision that lacks authoritative warning consent.</summary>
    public void RefuseUnverifiedCommit()
    {
        Move(COMMITTING, "refused");
        CheckedConsentVersion = null;
        var blocker = new FormCheckFinding("publication/review-required", "publication/review-required", "error", true, false,
            "Start a new publication check to review the current findings.", new());
        StoreReport(new(DraftVersion.ToString(CultureInfo.InvariantCulture), ContentHash, "block", [blocker])
        { BaselineToken = BaselineToken });
    }

    /// <summary>Whether the publisher accepted exactly <paramref name="warning"/> when the checks passed.</summary>
    public bool HasAccepted(FormCheckFinding warning) => StoredReport()?.Findings.Any(seen => seen.Code == warning.Code &&
        seen.Data is { } data && warning.Data is { } now && JsonElement.DeepEquals(data, now)) == true;

    /// <summary>Close a committing publication for a warning that arose after its checks. The report keeps the other
    /// warnings and issues tokens, so one new publication can accept them all.</summary>
    public void RefuseForNewWarning(FormCheckFinding warning, ReadOnlySpan<byte> signingKey)
    {
        var report = StoredReport() ?? new(DraftVersion.ToString(CultureInfo.InvariantCulture), ContentHash, "warn", []);
        var findings = report.Findings.Where(finding => finding.Code != warning.Code).Append(warning)
            .OrderBy(finding => finding.Key, StringComparer.Ordinal).ToArray();
        var reviewed = WithReviewTokens(report with { Findings = findings, Outcome = "warn" }, signingKey);
        Move(COMMITTING, "refused");
        CheckedConsentVersion = reviewed.ConsentPolicyVersion;
        StoreReport(reviewed);
    }

    private FormCheckReport? StoredReport() =>
        FindingsJson is null ? null : JsonSerializer.Deserialize<FormCheckReport>(FindingsJson);

    private bool IsRefused(FormCheckReport report) => report.Findings.Any(finding => finding.Blocking) ||
        (Mode == PUBLISH && !PublicationWarningReview.Covers(report.Findings, AcknowledgedFindingProofsJson));

    private void StoreReport(FormCheckReport report)
    {
        FindingsJson = Mode == CHECK || report.Findings.Count > 0
            ? JsonSerializer.Serialize(report with { BaselineToken = BaselineToken }) : null;
        CompletedAt = Status == COMMITTING ? null : DateTime.UtcNow;
    }

    /// <summary>Whether <paramref name="form"/>'s live survey is still the one a version-zero publication was admitted on.
    /// A later draft version is the authority by itself, so it always matches.</summary>
    public bool MatchesAdmittedLive(Form form) =>
        DraftVersion != 0 || FormDraft.ProjectLive(form).BaselineFor(form.ActiveDefinitionId) == BaselineToken;

    /// <summary>The content hash of <paramref name="form"/>'s live survey: the stored hash of a published version, else the hash
    /// of a legacy row's text, as a version-zero draft computes it. Null when nothing is live.</summary>
    public static string? LiveContentHash(Form form) =>
        form.ActiveDefinition is null ? null : form.ActiveDefinition.ContentHash ?? FormDraft.ProjectLive(form).ContentHash;

    /// <summary>Create the immutable version numbered <paramref name="number"/> and make it live on <paramref name="form"/>.</summary>
    public FormDefinition Publish(Form form, long number)
    {
        if (Status != COMMITTING || form.Id != FormId || form.TenantId != TenantId)
        {
            throw new InvalidOperationException("Only a checked publication can commit to its own form.");
        }
        var definition = FormDefinition.FromDraft(form, new(number, DraftVersion, JsonData, ContentHash),
            new ContentVersionStamp(DateTime.UtcNow, RequestedBy.UserId));
        form.Publish(definition);
        return definition;
    }

    /// <summary>Record the live definition of the form observed by the committing transaction.</summary>
    public void RecordActiveCommit(Form form, long number, bool unchanged)
    {
        if (form.Id != FormId || form.TenantId != TenantId || form.ActiveDefinition is not { } definition ||
            definition.Id <= 0 || definition.IsDeleted || definition.FormId != FormId || definition.TenantId != TenantId)
        {
            throw new InvalidOperationException("The publication has no saved live definition of its own form.");
        }
        Move(COMMITTING, PUBLISHED);
        DefinitionId = definition.Id;
        DefinitionNumber = number;
        Outcome = unchanged ? "unchanged" : PUBLISHED;
        CommittedAt = DateTime.UtcNow;
    }

    /// <summary>Release the form once post-commit processing finishes.</summary>
    public void Complete()
    {
        Move(PUBLISHED, "completed");
        CompletedAt = DateTime.UtcNow;
    }

    /// <summary>Release a failed operation without losing an earlier commit's facts.</summary>
    public void Fail()
    {
        if (CompletedAt.HasValue)
        {
            return;
        }
        Status = "failed";
        FailureReason = "Publication could not finish. Check the current live version before trying again.";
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
/// <param name="Note">Optional changelog entry for the published version.</param>
[Experimental("ENDATIX0009")]
public sealed record PublicationOptions(string? Note)
{
    /// <summary>The partial-response policy; keep_all is the only one supported.</summary>
    public string Partials { get; init; } = "keep_all";
    /// <summary>Individual warning proofs the publisher copied from a check report.</summary>
    public AcknowledgedFindingProof[]? AcknowledgedFindingProofs { get; init; }
    /// <summary>Server-assigned sequence within a check observation.</summary>
    public long? CheckAttempt { get; init; }
    /// <summary>Either <see cref="FormPublication.PUBLISH"/> or <see cref="FormPublication.CHECK"/>.</summary>
    public string Mode { get; init; } = FormPublication.PUBLISH;
    /// <summary>Baseline verified at admission for a projected draft.</summary>
    public string? BaselineToken { get; init; }

    internal void Validate()
    {
        if (Partials != "keep_all" || Mode is not (FormPublication.PUBLISH or FormPublication.CHECK))
        {
            throw new ArgumentException("Use keep_all and a supported publication mode.");
        }
    }
}

/// <summary>The finding key and opaque review token the publisher explicitly reviewed.</summary>
[Experimental("ENDATIX0009")]
public sealed record AcknowledgedFindingProof(string Key, string ReviewToken);

/// <summary>Authenticated tenant, form and requesting actor at admission.</summary>
[Experimental("ENDATIX0009")]
public sealed record PublicationRequester(long TenantId, long FormId, Actor Actor);

/// <summary>Operation returned by both start and poll; times are UTC.</summary>
[Experimental("ENDATIX0009")]
public sealed record PublicationView(long Id, long FormId, long DraftVersion, string Status,
    DateTime RequestedAt, DateTime? CommittedAt, DateTime? CompletedAt, long? DefinitionId,
    long? DefinitionNumber, string? Outcome, FormCheckReport? Findings, string? FailureReason)
{
    /// <summary>publish or check.</summary>
    public string Mode { get; init; } = FormPublication.PUBLISH;
    /// <summary>Identifies the version-zero observation when recorded.</summary>
    public string? BaselineToken { get; init; }
}
