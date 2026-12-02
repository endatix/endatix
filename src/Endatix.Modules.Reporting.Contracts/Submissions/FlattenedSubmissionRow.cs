using System.Text.Json;

namespace Endatix.Modules.Reporting.Contracts.Submissions;

/// <summary>
/// One submission as a reporting row: a value under each column of the form's reporting schema, in column order.
/// </summary>
/// <param name="SubmissionId">The submission the row was flattened from.</param>
/// <param name="FormId">The form the submission belongs to.</param>
/// <param name="IsComplete">Whether the submission is completed rather than a draft.</param>
/// <param name="IsTestSubmission">Whether the submission was made as a test.</param>
/// <param name="Columns">Every column of the schema in export order, answered or not.</param>
public sealed record FlattenedSubmissionRow(
    long SubmissionId,
    long FormId,
    bool IsComplete,
    bool IsTestSubmission,
    IReadOnlyList<FlattenedColumnValue> Columns);

/// <summary>
/// One cell of a <see cref="FlattenedSubmissionRow"/>.
/// </summary>
/// <param name="Key">The codebook key of the column, stable across form versions.</param>
/// <param name="Label">The column's header label.</param>
/// <param name="Value">The flattened value as the reporting export writes it, or null when the cell is empty.</param>
public sealed record FlattenedColumnValue(string Key, string Label, JsonElement? Value);
