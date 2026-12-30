using Ardalis.GuardClauses;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Versioning;

namespace Endatix.Core.Entities;

public partial class FormDefinition : TenantEntity, IAggregateRoot
{
    private readonly List<Submission> _submissions = [];

    private FormDefinition() { } // For EF Core

    /// <summary>
    /// A new version, a draft unless the caller says it is published. A draft that becomes a form's first version
    /// counts as never published: the form takes responses only after it is published.
    /// </summary>
    public FormDefinition(long tenantId, bool isDraft = true, string? jsonData = null)
        : base(tenantId)
    {
        jsonData ??= FormDefinitionDefaults.Json;
        IsDraft = isDraft;
        JsonData = jsonData;
    }

    /// <summary>
    /// Explicit Id for tests, imports, seeding. Must be positive. Normal path is the constructor (Id 0 until OnAdd).
    /// </summary>
    public static FormDefinition Create(long id, long tenantId, bool isDraft = true, string? jsonData = null)
    {
        Guard.Against.NegativeOrZero(id);
        FormDefinition definition = new(tenantId, isDraft, jsonData);
        definition.Id = id;
        return definition;
    }

    public IReadOnlyList<Submission> Submissions => _submissions.AsReadOnly();

    public bool IsDraft { get; private set; }

    /// <summary>
    /// Survey JSON for this definition: the exact published text for a published version. Callers that omit it get
    /// <see cref="FormDefinitionDefaults.Json"/>.
    /// </summary>
    public string JsonData
    {
        // A native JSON column can normalize the text. A published version keeps its exact text beside it.
        get => PublishedJson ?? field;
        private set;
    } = FormDefinitionDefaults.Json;

#pragma warning disable S1144 // EF Core sets it when it loads the definition, and FormDefinitionFactory in the tests.
    public long FormId { get; private set; }
#pragma warning restore S1144

    /// <summary>
    /// Updates the form definition's JSON data with the provided value, or keeps the current data if null is provided.
    /// </summary>
    /// <param name="jsonData">The new JSON data for the form definition, or null to keep the current data.</param>
    public void UpdateSchema(string? jsonData)
    {
        EnsureEditable();
        if (Source == ContentVersionSources.SAMPLE && jsonData is not null && jsonData != JsonData)
        {
            // Changed in place: now it is somebody's work.
            Source = null;
        }

        JsonData = jsonData ?? JsonData;
    }

    /// <summary>
    /// Updates the form definition's draft status with the provided value, or keeps the current status if null is provided.
    /// </summary>
    /// <param name="isDraft">The new draft status for the form definition, or null to keep the current status.</param>
    public void UpdateDraftStatus(bool? isDraft)
    {
        EnsureEditable();
        var wasDraft = IsDraft;
        IsDraft = isDraft ?? IsDraft;
        if ((!wasDraft || !IsDraft) && Source == ContentVersionSources.CREATE)
        {
            // Published in place, now or earlier by a host that does not know the mark. Flagging it as a draft again
            // does not make it a new form.
            Source = null;
        }
    }

    /// <summary>
    /// Soft-deletes the definition and the submissions loaded with it. It reaches only those: a form's deletion
    /// deletes all of the form's submissions by form instead (<c>IFormsRepository.DeleteSubmissionsAsync</c>).
    /// </summary>
    public override void Delete()
    {
        if (!IsDeleted)
        {
            // Only the submissions loaded with the definition.
            foreach (var submission in _submissions)
            {
                submission.Delete();
            }

            // Delete the form definition itself
            base.Delete();
        }
    }
}
