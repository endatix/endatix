namespace Endatix.Modules.Reporting.Contracts.Submissions;

/// <summary>
/// The submission cannot be flattened as it stands, and retrying will not change that. The form definition it was
/// made on gives one reporting key two meanings: a matrix whose categories cannot be told apart, or a question or
/// column whose key the form's reporting schema already uses for something else. A changed form definition fixes it;
/// a retry does not.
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
