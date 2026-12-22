using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Domain;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.Specifications;

namespace Endatix.Core.UseCases.Forms;

/// <summary>One response per person cannot be turned on once someone has sent several real responses.</summary>
internal static class RepeatResponses
{
    private const string ERROR_CODE = "repeat_responses";
    private const string COUNT_FIELD = "peopleWithSeveral";

    /// <summary>
    /// The 409 that says how many people sent more than one response, and names none of them;
    /// <see langword="null"/> when nobody did.
    /// </summary>
    public static async Task<Result<Form>?> FindConflictAsync(
        long formId,
        IRepository<Submission> submissionRepository,
        CancellationToken cancellationToken)
    {
        var submitters = await submissionRepository.ListAsync(
            new EligibleSingleSubmissionGateSubmitterIdsByFormIdSpec(formId),
            cancellationToken);
        var people = submitters
            .Where(submitter => !string.IsNullOrWhiteSpace(submitter))
            .GroupBy(submitter => submitter)
            .Count(responses => responses.Count() > 1);

        return people == 0
            ? null
            : Result<Form>.Conflict(new ConflictCount(ERROR_CODE, COUNT_FIELD, people), Message(people));
    }

    private static string Message(int people)
    {
        var who = people == 1 ? "1 person has" : $"{people} people have";
        return $"{who} already sent more than one response, so this limit can't be turned on.";
    }
}
