using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Identity.RefreshToken;

public class RefreshTokenHandler(ILoginSessions sessions) : ICommandHandler<RefreshTokenCommand, Result<AuthTokensDto>>
{
    public Task<Result<AuthTokensDto>> Handle(RefreshTokenCommand request, CancellationToken cancellationToken)
        => sessions.RedeemAsync(request, cancellationToken);
}
