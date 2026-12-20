using Endatix.Core.Infrastructure.Result;

namespace Endatix.Infrastructure.Identity.Authorization.Exceptions;

/// <summary>
/// Thrown by the authorization cache when a strategy returns no authorization data, carrying the strategy's result
/// status: <see cref="ResultStatus.Forbidden"/> means the request has no tenant, or the user is not approved for it.
/// </summary>
internal sealed class AuthorizationDataUnavailableException(ResultStatus status, string message) : InvalidOperationException(message)
{
    public ResultStatus Status { get; } = status;
}
