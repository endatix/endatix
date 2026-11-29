using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Entities.Identity;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity;
using Endatix.Core.UseCases.Identity.RefreshToken;

namespace Endatix.Core.Abstractions;

[Experimental("ENDATIX0009")]
public interface ILoginSessions
{
    Task<Result<AuthTokensDto>> StartAsync(User user, CancellationToken cancellationToken);
    Task<Result<AuthTokensDto>> RedeemAsync(RefreshTokenCommand request, CancellationToken cancellationToken);
    Task<Result<AuthTokensDto>> TransitionAsync(User user, AccessTokenIssueOptions destination, CancellationToken cancellationToken);
    Task<Result> RevokeAsync(User user, CancellationToken cancellationToken);
}
