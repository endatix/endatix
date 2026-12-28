using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;

namespace Endatix.Core.Abstractions.Submitters;

/// <summary>
/// Reads the account id of a resolved person.
/// </summary>
public static class SubmitterAccountExtensions
{
    /// <summary>
    /// The resolution's <see cref="SubmitterResolution.AccountId"/>, else that of the submitter record it names: a
    /// host's own <see cref="ISubmitterResolver"/> may not set one.
    /// </summary>
    /// <param name="submitters">The submitter records.</param>
    /// <param name="resolution">The resolved person.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The account id, or <see langword="null"/> when the person has no account.</returns>
    public static async Task<string?> AccountIdOfAsync(
        this IRepository<Submitter> submitters,
        SubmitterResolution resolution,
        CancellationToken cancellationToken) =>
        resolution is { AccountId: null, SubmitterId: long submitterId }
            ? (await submitters.GetByIdAsync(submitterId, cancellationToken))?.AccountId
            : resolution.AccountId;
}
