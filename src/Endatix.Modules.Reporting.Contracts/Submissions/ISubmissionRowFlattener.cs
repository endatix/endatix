namespace Endatix.Modules.Reporting.Contracts.Submissions;

/// <summary>
/// Flattens one submission into the row the reporting read model stores for it, on demand.
/// </summary>
/// <remarks>
/// The columns, their keys and labels, and every value come from the form's reporting schema and the same flattener
/// the read model uses. A form's columns are only ever added, as new versions and audience columns arrive, so a
/// later row can carry columns an earlier one did not: align cells by <see cref="FlattenedColumnValue.Key"/>, not by
/// position. The call writes no row; like every flatten, it may add the submission's audience and submitter profile
/// columns to the form's reporting schema.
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
