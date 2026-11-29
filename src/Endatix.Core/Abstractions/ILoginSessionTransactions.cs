using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Events;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;

namespace Endatix.Core.Abstractions;

/// <summary>Commits a provider's session transition and tenant audit as one operation.</summary>
[Experimental("ENDATIX0009")]
public interface ILoginSessionTransactions
{
    /// <summary>Runs the authorized command atomically, or refuses before it can change either store.</summary>
    Task<Result<AuthTokensDto>> ExecuteAsync(Func<Task<Result<AuthTokensDto>>> command, CancellationToken cancellationToken);

    /// <summary>Records an exit from the authenticated context even when the former tenant no longer exists.</summary>
    Task RecordExitAsync(TenantContextChangedEvent exited, CancellationToken cancellationToken);
}
