using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Result;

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
        IFormsRepository forms,
        CancellationToken cancellationToken)
    {
        var people = await forms.CountPeopleWithSeveralResponsesAsync(formId, cancellationToken);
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
