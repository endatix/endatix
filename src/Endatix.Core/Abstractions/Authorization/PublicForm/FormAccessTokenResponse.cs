namespace Endatix.Core.Abstractions.Authorization.PublicForm;

/// <summary>
/// The response a form access token was issued for. It only lets the caller search the lists of the version that
/// response was started on, while the response is open; it grants nothing on the response itself.
/// </summary>
/// <param name="SubmissionId">The response.</param>
/// <param name="LinkEndsAtUtc">
/// When the share link the token was issued for ends; <see langword="null"/> when it was issued for the response's
/// own token, whose expiry is read from the response.
/// </param>
public sealed record FormAccessTokenResponse(long SubmissionId, DateTime? LinkEndsAtUtc);
