namespace Endatix.Modules.Reporting.Contracts.Submissions;

/// <summary>
/// Flattens one submission into the row the reporting read model stores for it, on demand.
/// </summary>
/// <remarks>
/// <para>
/// The columns, their keys and labels, and every value come from the form's reporting schema and the same flattener
/// the read model uses. A form's columns are only ever added, as new versions and audience columns arrive, so a
/// later row can carry columns an earlier one did not: align cells by <see cref="FlattenedColumnValue.Key"/>, not by
/// position.
/// </para>
/// <para>
/// The call writes no flattened row, search copy or flatten state. Like every flatten, it can write the form's
/// reporting schema twice: it compiles and saves the schema when it is missing or behind the submission's
/// definition, and it adds the submission's audience and submitter profile columns. Both writes only add, are
/// idempotent, and commit in the Reporting module's own transaction, independently of any transaction the caller
/// holds. Both take the form's schema lock, so the call can wait on a definition rebuild of the same form: do not
/// call it while holding locks of your own.
/// </para>
/// <para>
/// The implementation is registered by the Reporting module; without it, nothing implements this interface.
/// </para>
/// </remarks>
public interface ISubmissionRowFlattener
{
    /// <summary>
    /// Returns the submission's flattened row, or null when the submission does not exist, was deleted, or belongs to
    /// another tenant or form. Drafts and test submissions are returned too; their row says which they are.
    /// </summary>
    /// <exception cref="SubmissionRowConflictException">
    /// The submission's definition gives a reporting key two meanings (an ambiguous matrix, or a conflict while
    /// compiling the schema or adding its columns); a retry fails the same way.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The form's reporting schema is not available. This and any other failure may pass on a later attempt.
    /// </exception>
    Task<FlattenedSubmissionRow?> FlattenAsync(SubmissionRowKey submission, CancellationToken cancellationToken);
}

/// <summary>The submission to flatten, by the ids that locate it.</summary>
public readonly record struct SubmissionRowKey(long TenantId, long FormId, long SubmissionId);
