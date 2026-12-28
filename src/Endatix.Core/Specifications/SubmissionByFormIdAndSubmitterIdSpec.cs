using Ardalis.Specification;
using Endatix.Core.Entities;
using Endatix.Core.Specifications.Common;

namespace Endatix.Core.Specifications;

/// <summary>
/// A person's real responses on a form: those of their submitter record, and those from before 0.7.0, which have no
/// submitter record and carry the account's id in <see cref="Submission.SubmittedBy"/>.
/// </summary>
public sealed class SubmissionByFormIdAndSubmitterIdSpec : SingleResultSpecification<Submission>
{
    /// <summary>The responses of a submitter record only, without those from before 0.7.0.</summary>
    /// <param name="formId">The form.</param>
    /// <param name="submitterId">The person's submitter record.</param>
    public SubmissionByFormIdAndSubmitterIdSpec(long formId, long submitterId)
        : this(formId, submitterId, accountId: null)
    {
    }

    /// <summary>
    /// The person's responses, then those from before 0.7.0: with a shared id, those may be someone else's.
    /// </summary>
    /// <param name="formId">The form.</param>
    /// <param name="submitterId">The person's submitter record, or <see langword="null"/> when they have none yet.</param>
    /// <param name="accountId">The person's account id, or <see langword="null"/> when they have no account.</param>
    public SubmissionByFormIdAndSubmitterIdSpec(long formId, long? submitterId, string? accountId)
    {
        FormId = formId;
        SubmitterId = submitterId;
        AccountId = accountId;

        Query.Where(s => s.FormId == formId && !s.IsTestSubmission);
        if (accountId is null)
        {
            Query.Where(s => s.SubmitterId != null && s.SubmitterId == submitterId);
        }
        else
        {
            Query.Where(s => (s.SubmitterId != null && s.SubmitterId == submitterId)
                || (s.SubmitterId == null && s.SubmittedBy == accountId && ExactText.Of(s.SubmittedBy) == accountId))
                .OrderBy(s => s.SubmitterId == null);
        }
    }

    /// <summary>The form whose responses are matched.</summary>
    public long FormId { get; }

    /// <summary>The submitter record matched, or <see langword="null"/> when the person has none yet.</summary>
    public long? SubmitterId { get; }

    /// <summary>The account id that responses from before 0.7.0 are matched by.</summary>
    public string? AccountId { get; }
}
