namespace Endatix.Core.Abstractions.Submitters;

/// <summary>
/// Resolution of a submitter from a claims principal.
/// </summary>
public sealed record SubmitterResolution(
    long? SubmitterId,
    string? DisplayId,
    string? ProfileSnapshot)
{
    /// <summary>
    /// The account id the person's responses from before 0.7.0 carry (<see cref="Entities.Submitter.AccountId"/>). Set
    /// for a signed-in person even while they have no submitter record.
    /// </summary>
    public string? AccountId { get; init; }
}
