using Endatix.Core.Infrastructure.Logging;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Identity.RefreshToken;

/// <summary>Exchanges a token pair for the next pair in the same login session.</summary>
/// <param name="AccessToken">The access token identifying the session.</param>
/// <param name="RefreshToken">The credential to consume.</param>
public record RefreshTokenCommand(
    [property: Sensitive(SensitivityType.Secret)] string AccessToken,
    [property: Sensitive(SensitivityType.Secret)] string RefreshToken) : ICommand<Result<AuthTokensDto>>;
