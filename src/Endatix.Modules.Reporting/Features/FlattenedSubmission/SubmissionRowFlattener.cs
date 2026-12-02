using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Specifications;
using Endatix.Modules.Reporting.Contracts.Submissions;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;

namespace Endatix.Modules.Reporting.Features.FlattenedSubmission;

/// <summary>
/// Flattens one submission on demand through the read model's recipe. It writes no row, search copy or flatten state;
/// the recipe may compile the form's schema and grow it with the submission's audience and submitter profile columns.
/// </summary>
internal sealed class SubmissionRowFlattener(
    IRepository<Submission> submissionRepository,
    SubmissionRowRecipe recipe) : ISubmissionRowFlattener
{
    public async Task<FlattenedSubmissionRow?> FlattenAsync(SubmissionRowKey submission, CancellationToken cancellationToken)
    {
        var source = await ReadAsync(submission, cancellationToken);
        if (source is null)
        {
            return null;
        }

        try
        {
            return await RowOfAsync(source, cancellationToken);
        }
        catch (ReportingSchemaAliasConflictException conflict)
        {
            // An ambiguous submitted matrix, or a schema compile or column merge with conflicting meanings: the same
            // definition fails the same way every time, so no retry fixes it.
            throw new SubmissionRowConflictException(submission, conflict.Message, conflict);
        }
    }

    // The read model fails a submission whose matrices are ambiguous; so does this one.
    private async Task<FlattenedSubmissionRow> RowOfAsync(Submission source, CancellationToken cancellationToken)
    {
        recipe.ValidateSubmittedMatrices(source.FormDefinition);
        var schema = await recipe.SchemaOfAsync(source, cancellationToken);
        using var flattened = await recipe.FlattenAsync(source, schema, cancellationToken);
        return new FlattenedSubmissionRow(
            source.Id,
            source.FormId,
            source.IsComplete,
            source.IsTestSubmission,
            [.. flattened.Schema.Columns.Select(column => Cell(column.Key, column.Label, flattened))]);
    }

    // The query filters hide a deleted submission; another tenant's or form's is not this caller's to read.
    private async Task<Submission?> ReadAsync(SubmissionRowKey key, CancellationToken cancellationToken)
    {
        var submission = await submissionRepository.SingleOrDefaultAsync(
            new SubmissionWithDefinitionAndFormSpec(key.FormId, key.SubmissionId),
            cancellationToken);
        return submission?.TenantId == key.TenantId && submission.FormId == key.FormId ? submission : null;
    }

    // Cloned, as the parsed answers are disposed on return.
    private static FlattenedColumnValue Cell(string key, string label, FlattenedAnswers flattened) =>
        new(key, label, flattened.Values.GetValueOrDefault(key)?.Clone());
}
