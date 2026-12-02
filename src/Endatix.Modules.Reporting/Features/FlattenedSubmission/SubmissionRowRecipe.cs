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
    IFormSchemaPersonalization schemaPersonalization,
    SubmitterProfileFields submitterProfileFields)
{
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
        var answers = JsonDocument.Parse(submission.JsonData);
        return new(mergedSchema, FlattenedSubmissionFlattener.Flatten(answers.RootElement, mergedSchema, catalogs, snapshots), answers);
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
