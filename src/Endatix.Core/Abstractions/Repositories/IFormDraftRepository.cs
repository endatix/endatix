using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Core.Abstractions.Repositories;

/// <summary>The published side of a draft, available while the draft upgrade is being finished.</summary>
/// <param name="PublishedJson">The active definition's JSON, or null for a form without one.</param>
/// <param name="PublishedNumber">The active definition's ordinal, including its legacy ordinal.</param>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0007")]
public sealed record PublishedDraftSource(string? PublishedJson, int? PublishedNumber);

/// <summary>The draft head and live definition as observed at the same point in time.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0007")]
public sealed record DraftComparison(long Version, int? PublishedNumber, string? PublishedJson, string? DraftJson)
{
    /// <summary>Opaque observation of the live definition selected for discard.</summary>
    public string? LiveTargetToken { get; init; }

    /// <summary>The stored hash, absent when the head has not been created.</summary>
    public string? DraftHash { get; init; }
    /// <summary>Identifies the projected live definition at the comparison's read point.</summary>
    public string? BaselineToken { get; init; }
}

/// <summary>Loads a tenant's form and saves its draft head and history together.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0007")]
public interface IFormDraftRepository
{
    /// <summary>Load the entire editor response at one database observation.</summary>
    Task<Result<DraftResponse>> ReadAsync(long tenantId, long formId, CancellationToken ct);
    /// <summary>Protect the live pointer and document until the conditional first write is committed.</summary>
    Task<Result<DraftResponse>> WriteProjectedAsync((long Tenant, long Form) key, Func<Task<Result<DraftResponse>>> write, CancellationToken ct);
    /// <summary>Reads the tenant's form unless its draft is awaiting adoption.</summary>
    Task<Result<Form>> FindReadableFormAsync(long tenantId, long formId, CancellationToken cancellationToken);
    /// <summary>Checks the same tenant and upgrade gate, without requiring unrelated form settings.</summary>
    async Task<Result<PublishedDraftSource>> ReadPublishedSourceAsync(long tenantId, long formId, CancellationToken ct)
    {
        var form = await FindReadableFormAsync(tenantId, formId, ct);
        return form.IsSuccess
            ? new PublishedDraftSource(form.Value.ActiveDefinition?.JsonData, await ActiveNumberAsync(form.Value, ct))
            : form.ToErrorResult<PublishedDraftSource>();
    }
    /// <summary>Reads admission, the active document and its ordinal, and the head in one consistent view.</summary>
    Task<Result<DraftComparison>> ReadComparisonAsync(long tenantId, long formId, CancellationToken cancellationToken);
    /// <summary>Reads the owning form and its active definition in the specified tenant.</summary>
    Task<Form?> FindFormAsync(long tenantId, long formId, CancellationToken cancellationToken);
    /// <summary>Whether the upgrade still needs to adopt this form's legacy draft.</summary>
    Task<bool> IsUpgradePendingAsync(long formId, CancellationToken cancellationToken);
    /// <summary>Reads the head tracked for a conditional save.</summary>
    Task<FormDraft?> FindHeadAsync(long formId, CancellationToken cancellationToken);
    /// <summary>Reads the ordinal of the current published definition, if one exists.</summary>
    Task<int?> ActiveNumberAsync(Form form, CancellationToken cancellationToken);
    /// <summary>Reads the actor at the requested version without reading its payload.</summary>
    Task<Actor?> LastActorAsync(long formId, long version, CancellationToken cancellationToken);
    /// <summary>Reads the most recent snapshot position for the periodic snapshot interval.</summary>
    Task<long> LatestSnapshotVersionAsync(long formId, long throughVersion, CancellationToken cancellationToken);
    /// <summary>Commits the head and every row together, returning false when another writer won.</summary>
    Task<bool> SaveOrConcedeAsync(FormDraft head, IReadOnlyList<FormDraftOperation> rows, CancellationToken cancellationToken);
}
