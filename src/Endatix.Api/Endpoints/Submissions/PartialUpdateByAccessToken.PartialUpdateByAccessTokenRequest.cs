using Endatix.Core.Infrastructure.Logging;

namespace Endatix.Api.Endpoints.Submissions;

/// <summary>
/// Request to partially update submission using access token.
/// </summary>
public class PartialUpdateByAccessTokenRequest : BasePublicSubmissionRequest
{
    /// <summary>
    /// The access token.
    /// </summary>
    [Sensitive(SensitivityType.Secret)]
    public string? Token { get; set; }
}
