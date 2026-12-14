namespace Endatix.Core.Abstractions.Submissions;

/// <summary>
/// Claims extracted from a validated access token.
/// </summary>
/// <param name="SubmissionId">The submission ID from the token</param>
/// <param name="Permissions">Collection of granted permissions</param>
/// <param name="ExpiresAt">UTC timestamp when the token expires</param>
/// <param name="Stamp">
/// What the issuer bound the token to, opaque to Core; <see cref="ISubmissionAccessTokenGate"/> reads it.
/// <see langword="null"/> for a token issued without one.
/// </param>
public record SubmissionAccessTokenClaims(
    long SubmissionId,
    IEnumerable<string> Permissions,
    DateTime ExpiresAt,
    string? Stamp = null)
{
    /// <summary>
    /// A fill-in token (<c>submit</c> without <c>edit</c>) saves a response while it is open: once the response has
    /// ended, saving follows the submission token's after-completion rule. A token that carries <c>edit</c> is a
    /// deliberate grant on a finished response and is not affected; reading is not affected either.
    /// </summary>
    public bool EndsWithResponse =>
        Permissions.Contains(SubmissionAccessTokenPermissions.Submit.Name)
        && !Permissions.Contains(SubmissionAccessTokenPermissions.Edit.Name);
}
