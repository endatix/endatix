using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.Abstractions.Repositories;

/// <summary>Provides the request repository and isolates each attempt at a conditional draft write.</summary>
[System.Diagnostics.CodeAnalysis.Experimental("ENDATIX0010")]
public interface IFormDraftSession
{
    /// <summary>The repository in the current request scope.</summary>
    IFormDraftRepository Repository { get; }

    /// <summary>Runs the write while holding the form's live target, so a version-zero write or a guarded discard
    /// commits against the projection it checked. The callback must use the supplied repository: each owned attempt
    /// has a fresh change tracker.</summary>
    Task<Result<T>> WriteLockedAsync<T>((long Tenant, long Form) key, Func<IFormDraftRepository, Task<Result<T>>> write, CancellationToken ct);

    /// <summary>Runs a discard as <see cref="WriteLockedAsync{T}"/> does, after holding off a new publication of the form until
    /// it commits. While a publication can still go live it answers a conflict that names it, without running the
    /// discard. Inside a caller's transaction the hold lasts until that ends.</summary>
    Task<Result<T>> DiscardLockedAsync<T>((long Tenant, long Form) key, Func<IFormDraftRepository, Task<Result<T>>> discard, CancellationToken ct);
}
