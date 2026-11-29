using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Core.Abstractions.Repositories;

/// <summary>Runs a conditional draft mutation against the locked live pointer and definition.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0007")]
public interface ILockedDraftWrite
{
    /// <summary>The callback must use the supplied repository: each owned attempt has a fresh change tracker.</summary>
    Task<Result<DraftResponse>> ExecuteAsync((long Tenant, long Form) key, Func<IFormDraftRepository, Task<Result<DraftResponse>>> write, CancellationToken ct);
}
