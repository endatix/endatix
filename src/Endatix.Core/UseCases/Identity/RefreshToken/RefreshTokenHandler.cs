using Endatix.Core.Abstractions;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Identity.RefreshToken;

/// <summary>Exchanges the presented access and refresh pair through the login session store.</summary>
public class RefreshTokenHandler(ILoginSessions sessions) : ICommandHandler<RefreshTokenCommand, Result<AuthTokensDto>>
{
    /// <inheritdoc />
    public Task<Result<AuthTokensDto>> Handle(RefreshTokenCommand request, CancellationToken cancellationToken)
        => sessions.RedeemAsync(request, cancellationToken);
}
