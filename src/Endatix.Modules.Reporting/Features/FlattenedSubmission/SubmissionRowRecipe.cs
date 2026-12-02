using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.Submissions;
using Endatix.Modules.Reporting.Features.FormSchema;
using Endatix.Modules.Reporting.Features.FormSchema.Choices;
using Endatix.Modules.Reporting.Features.FormSchema.FormSchema;
using Endatix.Modules.Reporting.Features.FormSchema.Personalization;
using Endatix.Modules.Reporting.Features.FormSchema.SubmitterProfile;

namespace Endatix.Modules.Reporting.Features.FlattenedSubmission;

/// <summary>
/// How one submission becomes a reporting row: the schema with its frozen audience columns, the snapshots frozen on
/// the response, and the choice catalogs of the definition it was made on. The read model and the per-submission
/// contract both flatten through it, so the two rows cannot drift.
/// </summary>
internal sealed class SubmissionRowRecipe(
    IFormSchemaProvider schemaProvider,
    IFormSchemaPersonalization schemaPersonalization,
    SubmitterProfileFields submitterProfileFields)
{
    private readonly SubmittedMatrixDefinition _submittedMatrices = new();

    /// <summary>
    /// Fails a definition whose submitted matrices have categories no code can tell apart, before anything is written.
    /// Null, as for a draft the read model skips, checks nothing.
    /// </summary>
    /// <exception cref="ReportingSchemaAliasConflictException">Two categories of a matrix share one meaning.</exception>
    public void ValidateSubmittedMatrices(FormDefinition? definition) => _submittedMatrices.Validate(definition);

    /// <summary>The compiled schema of the definition the submission was made on, compiling it when missing.</summary>
    /// <exception cref="InvalidOperationException">No schema can be compiled, as when the form is gone.</exception>
    public async Task<Domain.FormSchema> SchemaOfAsync(Submission submission, CancellationToken cancellationToken) =>
        await schemaProvider.GetOrCompileAsync(
            submission.TenantId,
            submission.FormId,
            submission.FormDefinitionId,
            cancellationToken)
        ?? throw new InvalidOperationException(
            $"Form export schema is not available for form {submission.FormId}, definition {submission.FormDefinitionId}.");

    /// <summary>
    /// Flattens the submission. Adding its audience and submitter profile columns may grow and save the form's
    /// schema, as every flatten does; nothing else is written.
    /// </summary>
    public async Task<FlattenedAnswers> FlattenAsync(
        Submission submission,
        Domain.FormSchema schema,
        CancellationToken cancellationToken)
    {
        var personalization = PersonalizationReader.Read(submission.PersonalizationSnapshot);
        var mergedSchema = await schemaPersonalization.IncludeAsync(schema, personalization, cancellationToken);
        ResponseSnapshots snapshots = new(personalization, submitterProfileFields.Read(submission.SubmitterProfileSnapshot));
        // The definition the submission was made on: a question added or removed in another version was never shown.
        var catalogs = ChoiceCatalogs.Read(schema.Codebook, submission.IsComplete, submission.FormDefinition?.JsonData);
        return Owning(
            JsonDocument.Parse(submission.JsonData),
            answers => new(
                mergedSchema,
                FlattenedSubmissionFlattener.Flatten(answers.RootElement, mergedSchema, catalogs, snapshots),
                answers));
    }

    // The result disposes the answers, or this does when flattening fails.
    private static FlattenedAnswers Owning(JsonDocument answers, Func<JsonDocument, FlattenedAnswers> flatten)
    {
        try
        {
            return flatten(answers);
        }
        catch
        {
            answers.Dispose();
            throw;
        }
    }
}

/// <summary>
/// A flattened submission: one value per column of <see cref="Schema"/>, by column key. The values may point into the
/// parsed answers, so read them before disposing.
/// </summary>
internal sealed class FlattenedAnswers(
    MergedFormSchema schema,
    Dictionary<string, JsonElement?> values,
    JsonDocument answers) : IDisposable
{
    public MergedFormSchema Schema { get; } = schema;

    public Dictionary<string, JsonElement?> Values { get; } = values;

    public void Dispose() => answers.Dispose();
}
