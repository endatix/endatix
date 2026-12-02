namespace Endatix.Modules.Reporting.Contracts.Submissions;

/// <summary>
/// Flattens one submission into the row a reporting export writes for it, on demand and without writing anything.
/// </summary>
/// <remarks>
/// The columns, their keys and labels, and every value come from the form's reporting schema and the same flattener
/// the reporting read model uses, so a caller that appends one row at a time lines up with the bulk exports.
/// </remarks>
public interface ISubmissionRowFlattener
{
    /// <summary>
    /// Returns the submission's flattened row, or null when the submission does not exist, was deleted, or belongs to
    /// another tenant or form. Drafts and test submissions are returned too; their row says which they are.
    /// </summary>
    /// <exception cref="InvalidOperationException">The form's reporting schema is not available.</exception>
    Task<FlattenedSubmissionRow?> FlattenAsync(SubmissionRowKey submission, CancellationToken cancellationToken);
}

/// <summary>The submission to flatten, by the ids that locate it.</summary>
public readonly record struct SubmissionRowKey(long TenantId, long FormId, long SubmissionId);
