using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;
using Endatix.Core.UseCases.Identity.RefreshToken;

namespace Endatix.Core.Abstractions;

/// <summary>Manages renewable sessions for locally authenticated users.</summary>
[Experimental("ENDATIX0009")]
public interface ILoginSessions
{
    /// <summary>Starts a distinct login after successful credential validation.</summary>
    Task<Result<AuthTokensDto>> StartAsync(User user, CancellationToken cancellationToken);
    /// <summary>Consumes a current refresh credential and issues its replacement.</summary>
    Task<Result<AuthTokensDto>> RedeemAsync(RefreshTokenCommand request, CancellationToken cancellationToken);
    /// <summary>Moves the authenticated session to an authorized tenant context.</summary>
    Task<Result<AuthTokensDto>> TransitionAsync(User user, AccessTokenIssueOptions destination, CancellationToken cancellationToken);
    /// <summary>Ends renewal for the authenticated session.</summary>
    Task<Result> RevokeAsync(User user, CancellationToken cancellationToken);
}
