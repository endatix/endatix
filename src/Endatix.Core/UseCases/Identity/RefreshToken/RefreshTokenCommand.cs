using Endatix.Core.Infrastructure.Logging;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Identity.RefreshToken;

public record RefreshTokenCommand(
    [property: Sensitive(SensitivityType.Secret)] string AccessToken,
    [property: Sensitive(SensitivityType.Secret)] string RefreshToken) : ICommand<Result<AuthTokensDto>>;
