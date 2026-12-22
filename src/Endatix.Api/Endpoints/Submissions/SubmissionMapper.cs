using System.Text.Json;
using Endatix.Core.Entities;
using Endatix.Core.UseCases.Submissions;
using Endatix.Core.UseCases.Submissions.GetByToken;

namespace Endatix.Api.Endpoints.Submissions;

public static class SubmissionMapper
{
    /// <summary>Maps a submission without its token: the default for every response that is not the respondent's own.</summary>
    public static T Map<T>(Submission submission) where T : SubmissionModel, new() =>
        MapCore<T>(submission, includeToken: false);

    /// <summary>Maps a collection of submission entities to API models.</summary>
    public static IEnumerable<T> Map<T>(IEnumerable<Submission> submissions) where T : SubmissionModel, new() =>
        submissions.Select(Map<T>).ToList();

    /// <summary>
    /// Maps a submission with its token. Only for a caller who holds or is entitled to that token: the respondent
    /// on Create, Open (without an access token) and PartialUpdateByToken (GetByToken through
    /// <see cref="MapWithTokenToSubmissionDetails"/>), and an authorized admin on CreateOnBehalf, who
    /// shares it with the person the submission is for. Never for a response reachable with an access token.
    /// </summary>
    public static T MapWithToken<T>(Submission submission) where T : SubmissionModel, new() =>
        MapCore<T>(submission, includeToken: true);

    private static T MapCore<T>(Submission submission, bool includeToken) where T : SubmissionModel, new() => new T
    {
        Id = submission.Id.ToString(),
        IsComplete = submission.IsComplete,
        JsonData = submission.JsonData,
        FormId = submission.FormId.ToString(),
        FormDefinitionId = submission.FormDefinitionId.ToString(),
        CurrentPage = submission.CurrentPage,
        Metadata = submission.Metadata,
        Token = includeToken ? submission.Token?.Value : null,
        CompletedAt = submission.CompletedAt,
        StartedAt = submission.StartedAt,
        CreatedAt = submission.CreatedAt,
        ModifiedAt = submission.ModifiedAt,
        Status = submission.Status.Code,
        SubmittedBy = submission.SubmittedBy,
        SubmitterId = submission.SubmitterId?.ToString(),
        SubmitterDisplayId = submission.SubmitterDisplayId,
        SubmitterProfile = ParseSubmitterProfile(submission.SubmitterProfileSnapshot),
        IsTestSubmission = submission.IsTestSubmission,
        CollectionStatus = submission.CollectionStatus.Code,
        Personalization = PersonalizationReader.Read(submission.PersonalizationSnapshot, includeValues: false),
    };

    /// <summary>Maps a submission DTO to the API model.</summary>
    public static SubmissionModel MapFromDto(SubmissionDto dto) => new SubmissionModel
    {
        Id = dto.Id.ToString(),
        IsComplete = dto.IsComplete,
        JsonData = dto.JsonData,
        FormId = dto.FormId.ToString(),
        FormDefinitionId = dto.FormDefinitionId.ToString(),
        CurrentPage = dto.CurrentPage,
        CompletedAt = dto.CompletedAt,
        StartedAt = dto.StartedAt,
        CreatedAt = dto.CreatedAt,
        ModifiedAt = dto.ModifiedAt,
        Metadata = dto.Metadata,
        Status = dto.Status,
        SubmittedBy = dto.SubmittedBy,
        SubmitterId = dto.SubmitterId?.ToString(),
        SubmitterDisplayId = dto.SubmitterDisplayId,
        SubmitterProfile = dto.SubmitterProfile,
        IsTestSubmission = dto.IsTestSubmission,
        CollectionStatus = dto.CollectionStatus
    };

    /// <summary>
    /// Maps a submission with its definition and form to submission details, without the token. The form theme is
    /// returned when it is loaded: the GetById and GetByAccessToken handlers load it only when the form's PDF settings use it.
    /// </summary>
    public static SubmissionDetailsModel MapToSubmissionDetails(Submission submission)
    {
        var mappedModel = MapDetailsCore(submission, includeToken: false);
        mappedModel.FormDefinition?.ThemeModel = submission.Form?.Theme?.JsonData;
        return mappedModel;
    }

    /// <summary>
    /// Maps the submission a token resumes, with the token, for the respondent who already holds it (GetByToken). The
    /// definition is the one the submission is bound to, not the form's active one, and only when the caller may read it
    /// (<see cref="ResumedSubmission.CanReadDefinition"/>); otherwise it is left out. The same rules as
    /// <see cref="MapWithToken{T}"/> apply. The theme, reCAPTCHA and custom questions stay empty: they are the form's
    /// current settings, which the respondent page reads from the active definition and lays over the bound one.
    /// </summary>
    public static SubmissionDetailsModel MapWithTokenToSubmissionDetails(ResumedSubmission resumed) =>
        resumed.CanReadDefinition
            ? MapDetailsCore(resumed.Submission, includeToken: true)
            : MapWithToken<SubmissionDetailsModel>(resumed.Submission);

    private static SubmissionDetailsModel MapDetailsCore(Submission submission, bool includeToken)
    {
        var mappedModel = MapCore<SubmissionDetailsModel>(submission, includeToken);
        if (submission.FormDefinition is not null)
        {
            mappedModel.FormDefinition = new()
            {
                Id = submission.FormDefinition.Id.ToString(),
                IsDraft = submission.FormDefinition.IsDraft,
                JsonData = submission.FormDefinition.JsonData,
                CreatedAt = submission.FormDefinition.CreatedAt,
                ModifiedAt = submission.FormDefinition.ModifiedAt
            };
        }

        return mappedModel;
    }

    private static IReadOnlyDictionary<string, string>? ParseSubmitterProfile(string? snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(snapshot);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
