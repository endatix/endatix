using System.Security.Claims;
using Endatix.Core.Abstractions.Submitters;
using Endatix.Core.Entities;
using Endatix.Core.Infrastructure.Logging;
using Endatix.Core.Infrastructure.Messaging;
using Endatix.Core.Infrastructure.Result;

namespace Endatix.Core.UseCases.Submissions.Create;

/// <summary>
/// Command used for creating a form Submission entry.
/// </summary>
/// <param name="FormId"></param>
/// <param name="JsonData"></param>
/// <param name="Metadata"></param>
/// <param name="CurrentPage"></param>
/// <param name="IsComplete"></param>
/// <param name="ReCaptchaToken"></param>
/// <param name="RequiredPermission"></param>
/// <param name="SubmitterPrincipal"></param>
/// <param name="Submitter"></param>
/// <param name="CollectionOutcome">
/// Optional collection outcome: a registered closed-phase status that is not server-only (<see cref="CollectionOutcomes"/>).
/// It ends the interview like a completion, and the submission is created in it. A server-only status such as
/// <c>quota_full</c> is refused; the server closes a submission with <see cref="Submission.Close(CollectionStatus)"/> instead.
/// </param>
/// <param name="PersonalizationSnapshot">Frozen audience values for a trusted on-behalf create.</param>
/// <param name="IsTest">
/// The caller's explicit choice of a test or a real submission. <see langword="true"/> needs <c>forms.test</c>.
/// When <see langword="null"/>, <paramref name="IsTestParticipant"/> decides.
/// </param>
/// <param name="IsTestParticipant">The person the on-behalf create is for is a test participant on the form.</param>
/// <param name="OpenSubmission">
/// The respondent's open creates the submission: it is saved <c>viewed</c>, with its start recorded
/// (<see cref="SubmissionCreateArgs.OpenSubmission"/>).
/// </param>
public record CreateSubmissionCommand(
    long FormId,
    string? JsonData,
    string? Metadata,
    int? CurrentPage,
    bool? IsComplete,
    string? ReCaptchaToken,
    [property: LogValue] string RequiredPermission,
    ClaimsPrincipal? SubmitterPrincipal = null,
    SubmitterInput? Submitter = null,
    [property: LogValue] string? CollectionOutcome = null,
    string? PersonalizationSnapshot = null,
    bool? IsTest = null,
    bool IsTestParticipant = false,
    bool OpenSubmission = false
) : ICommand<Result<Submission>>
{
    /// <summary>
    /// The token of the respondent's earlier, unfinished response, which this one replaces because it expired or was
    /// deleted in the last days (<see cref="Specifications.EarlierResponseVersion.ReplaceableFor"/>). The new submission
    /// stays on that response's form version, so its own token reads that version. A token that cannot be used is
    /// ignored, without saying so.
    /// </summary>
    public string? PreviousToken { get; init; }
}
