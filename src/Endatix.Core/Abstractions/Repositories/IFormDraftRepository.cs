using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Core.Abstractions.Repositories;

/// <summary>The draft head and live definition as observed at the same point in time.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public sealed record DraftComparison(long Version, int? PublishedNumber, string? PublishedJson, string? DraftJson)
{
    /// <summary>Opaque observation of the live definition selected for discard.</summary>
    public string? LiveTargetToken { get; init; }

    /// <summary>The stored hash, absent when the head has not been created.</summary>
    public string? DraftHash { get; init; }
    /// <summary>Identifies the projected live definition at the comparison's read point.</summary>
    public string? BaselineToken { get; init; }
}

/// <summary>What a draft write needs of its form: identity and live pointer, without either survey document.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public sealed record DraftTarget(long FormId, long TenantId, long? ActiveDefinitionId);

/// <summary>Loads a tenant's form and saves its draft head and history together.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public interface IFormDraftRepository
{
    /// <summary>Load the entire editor response at one database observation.</summary>
    Task<Result<DraftResponse>> ReadAsync(long tenantId, long formId, CancellationToken ct);
    /// <summary>Reads the active document and its ordinal, and the head in one consistent view.</summary>
    Task<Result<DraftComparison>> ReadComparisonAsync(long tenantId, long formId, CancellationToken cancellationToken);
    /// <summary>Reads the tenant's form as a write target: not found, or a 409 when its numbers need reconciliation.</summary>
    Task<Result<DraftTarget>> FindTargetAsync(long tenantId, long formId, CancellationToken cancellationToken);
    /// <summary>The draft head, tracked for a conditional save; null before the first write.</summary>
    Task<FormDraft?> FindHeadAsync(DraftTarget target, CancellationToken cancellationToken);
    /// <summary>The live survey to import into the draft: the active definition's text, or the default survey.</summary>
    Task<string> ImportLiveAsync(DraftTarget target, CancellationToken cancellationToken);
    /// <summary>Reads the ordinal of the current published definition, if one exists.</summary>
    Task<int?> ActiveNumberAsync(DraftTarget target, CancellationToken cancellationToken);
    /// <summary>Reads who wrote the head's version and the journal records since its latest draft snapshot, without payloads.</summary>
    Task<DraftHistory> ReadHistoryAsync(FormDraft head, CancellationToken cancellationToken);
    /// <summary>Reads the most recent draft snapshot position for the periodic snapshot interval.</summary>
    Task<long> LatestSnapshotVersionAsync(long formId, long throughVersion, CancellationToken cancellationToken);
    /// <summary>Commits the head and every row together, returning false when another writer won.</summary>
    Task<bool> SaveUnlessMovedAsync(FormDraft head, IReadOnlyList<FormDraftOperation> rows, CancellationToken cancellationToken);
}
