using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Versioning;

namespace Endatix.Core.UseCases.FormDrafts;

/// <summary>Compare the current draft to the form's live definition.</summary>
[Experimental("ENDATIX0010")]
public sealed record ReadDraftDiff(long FormId) : IQuery<Result<DraftDiffResponse>>;

/// <summary>A display-only comparison of the live definition with the draft. PublishedNumber is null before
/// the first publication, and then there are no changes. A response with changes carries both canonical texts,
/// so a unified JSON view renders from the same read.</summary>
public sealed record DraftDiffResponse(
    [property: JsonIgnore] long Version,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? PublishedNumber,
    IReadOnlyList<SurveyChange> Changes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PublishedJson = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DraftJson = null)
{
    /// <summary>Opaque observation of the live definition, for a discard's If-Live-Target; absent when nothing is live.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LiveTargetToken { get; init; }

    /// <summary>Opaque proof of the projected document and its live pointer; absent on a persisted head.</summary>
    public string? BaselineToken { get; init; }

    /// <summary>Compare the head with the live definition read at the same point.</summary>
    [Experimental("ENDATIX0010")]
    public static DraftDiffResponse From(DraftComparison comparison) => From(comparison, SurveyDiffBudget.Default);

    [Experimental("ENDATIX0010")]
    internal static DraftDiffResponse From(DraftComparison comparison, SurveyDiffBudget budget)
    {
        var (head, live) = comparison;
        var response = live.ActiveDefinitionId is null
            ? new DraftDiffResponse(head.Version, live.Number, [])
            : Compare(head.Version, live.Number, (live.Json, head.JsonData), budget);
        return response with
        {
            BaselineToken = head.BaselineFor(live.ActiveDefinitionId),
            LiveTargetToken = FormDraft.LiveTargetFor(head.TenantId, head.FormId, live.ActiveDefinitionId, live.Json)
        };
    }

    private static DraftDiffResponse Compare(long version, int? number, (string Published, string Draft) json, SurveyDiffBudget budget)
    {
        string published, draft;
        try
        {
            published = CanonicalSurveyJson.WritePublished(json.Published);
            draft = CanonicalSurveyJson.WritePublished(json.Draft);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return CompareStored(version, number, json);
        }
        var changes = SurveyDiff.Compare(published, draft, budget);
        if (changes?.Count == 0)
        {
            return new DraftDiffResponse(version, number, changes);
        }
        return changes is null || changes.Any(TooDeepToWrite)
            ? WholeDocument(version, number, (published, draft))
            : new DraftDiffResponse(version, number, changes, published, draft);
    }

    // A legacy writer can store text the parser refuses, such as nesting past its depth limit. Such a survey
    // is projected and discarded as stored, so compare the stored texts: equal, or one whole-document change.
    private static DraftDiffResponse CompareStored(long version, int? number, (string Published, string Draft) json) =>
        json.Published == json.Draft
            ? new DraftDiffResponse(version, number, [])
            : WholeDocument(version, number, json);

    private static DraftDiffResponse WholeDocument(long version, int? number, (string Published, string Draft) json) =>
        new(version, number, [new SurveyChange("changed", "")], json.Published, json.Draft);

    // The serializer's default depth, which the API keeps, less the envelope above a change value: the response
    // object, its changes array and the change object. A survey the parser accepts can nest a value deeper.
    private const int MAX_VALUE_DEPTH = 64 - 3;

    private static bool TooDeepToWrite(SurveyChange change) =>
        Exceeds(change.Before, MAX_VALUE_DEPTH) || Exceeds(change.After, MAX_VALUE_DEPTH);

    private static bool Exceeds(JsonElement? value, int levels) => value?.ValueKind switch
    {
        JsonValueKind.Object => levels == 0 || value.Value.EnumerateObject().Any(property => Exceeds(property.Value, levels - 1)),
        JsonValueKind.Array => levels == 0 || value.Value.EnumerateArray().Any(item => Exceeds(item, levels - 1)),
        _ => false
    };
}
