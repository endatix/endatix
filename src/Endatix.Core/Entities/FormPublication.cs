using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Abstractions;

namespace Endatix.Core.Entities;

/// <summary>A publication checks and commits the survey as it was when requested.</summary>
/// <remarks>Only the stored shape for now: the publish workflow that creates and moves these rows comes later.</remarks>
[Experimental("ENDATIX0009")]
public sealed class FormPublication : TenantEntity
{
    private FormPublication() { }

    /// <summary>Form on which the caller requested publication.</summary>
    public long FormId { get; internal init; }
    /// <summary>Check operations stop before the live commit.</summary>
    public string Mode { get; internal init; } = "publish";
    /// <summary>Admission order of check runs for the same observation, independent of worker clocks.</summary>
    public long? CheckAttempt { get; internal init; }
    /// <summary>Identity of the observed legacy projection, for version zero.</summary>
    public string? BaselineToken { get; internal init; }
    /// <summary>ETag version copied from the editable head.</summary>
    public long DraftVersion { get; internal init; }
    /// <summary>Exact survey text; a later draft save does not replace it.</summary>
    public string JsonData { get; internal init; } = null!;
    /// <summary>Canonical hash at admission.</summary>
    public string ContentHash { get; internal init; } = null!;
    /// <summary>Legacy warning-key storage. These keys do not authorize publication.</summary>
    public string AcknowledgedFindings { get; internal init; } = "[]";
    /// <summary>The exact individual proof pairs supplied at admission, in request order.</summary>
    public string? AcknowledgedFindingProofsJson { get; internal init; }
    /// <summary>The consent policy used by the persisted final check. Null identifies an older decision.</summary>
    public int? CheckedConsentVersion { get; internal init; }
    /// <summary>Optional changelog entry for the published version.</summary>
    public string? Note { get; internal init; }
    /// <summary>Actor whose permission authorized the request.</summary>
    public Actor RequestedBy { get; internal init; } = null!;
    /// <summary>Persisted stage; compare-and-set token for duplicate deliveries.</summary>
    public string Status { get; internal init; } = "queued";
    /// <summary>Frozen-document check report, when there are findings.</summary>
    public string? FindingsJson { get; internal init; }
    /// <summary>Author-written diagnostic suitable for a form editor.</summary>
    public string? FailureReason { get; internal init; }
    /// <summary>Published or unchanged once the commit has succeeded.</summary>
    public string? Outcome { get; internal init; }
    /// <summary>Live definition identified by the commit.</summary>
    public long? DefinitionId { get; internal init; }
    /// <summary>Published ordinal of that definition.</summary>
    public int? DefinitionNumber { get; internal init; }
    /// <summary>UTC time the caller requested publication.</summary>
    public DateTime RequestedAt { get; internal init; }
    /// <summary>UTC time the live definition was determined.</summary>
    public DateTime? CommittedAt { get; internal init; }
    /// <summary>UTC terminal time; null holds the one-unfinished-publication slot.</summary>
    public DateTime? CompletedAt { get; internal init; }
}
