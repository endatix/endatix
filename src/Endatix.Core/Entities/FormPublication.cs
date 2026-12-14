using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions;

namespace Endatix.Core.Entities;

/// <summary>A publication checks and commits the survey as it was when requested.</summary>
/// <remarks>Only the stored shape for now: the publish workflow that creates and moves these rows comes later.</remarks>
[Experimental("ENDATIX0009")]
#pragma warning disable S1144 // EF Core sets these when it loads a publication.
public sealed class FormPublication : TenantEntity
{
    private FormPublication() { }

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
    /// <summary>Legacy warning-key storage. These keys do not authorize publication.</summary>
    public string AcknowledgedFindings { get; private set; } = "[]";
    /// <summary>The exact individual proof pairs supplied at admission, in request order.</summary>
    public string? AcknowledgedFindingProofsJson { get; private set; }
    /// <summary>The consent policy used by the persisted final check. Null identifies an older decision.</summary>
    public int? CheckedConsentVersion { get; private set; }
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
}
#pragma warning restore S1144
