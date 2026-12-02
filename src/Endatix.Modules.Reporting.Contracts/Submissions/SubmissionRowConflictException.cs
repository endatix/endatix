namespace Endatix.Modules.Reporting.Contracts.Submissions;

/// <summary>
/// The submission cannot be flattened as it stands, and retrying will not change that: the form definition it was
/// made on has a matrix whose categories cannot be told apart, so no reporting code identifies the answer.
/// </summary>
/// <remarks>
/// Treat it as a permanent failure of this submission. Any other exception from
/// <see cref="ISubmissionRowFlattener.FlattenAsync"/> may succeed on a later attempt.
/// </remarks>
public sealed class SubmissionRowConflictException(SubmissionRowKey submission, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    /// <summary>The submission that cannot be flattened.</summary>
    public SubmissionRowKey Submission { get; } = submission;
}
