using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Core.Abstractions.Repositories;

/// <summary>Provides the request repository and isolates each attempt at a conditional draft write.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0007")]
public interface IFormDraftSession
{
    /// <summary>The repository in the current request scope.</summary>
    IFormDraftRepository Repository { get; }

    /// <summary>The callback must use the supplied repository: each owned attempt has a fresh change tracker.</summary>
    Task<Result<DraftResponse>> WriteLockedAsync((long Tenant, long Form) key, Func<IFormDraftRepository, Task<Result<DraftResponse>>> write, CancellationToken ct);
}
