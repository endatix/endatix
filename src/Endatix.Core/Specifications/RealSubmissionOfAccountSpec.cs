using System.Globalization;
using Ardalis.Specification;
using Endatix.Core.Entities;
using Endatix.Core.Specifications.Common;

namespace Endatix.Core.Specifications;

/// <summary>
/// The real responses on a form of the person a response from before 0.7.0 names in <see cref="Submission.SubmittedBy"/>:
/// other responses from before 0.7.0, and those of a submitter record with that <see cref="Submitter.AccountId"/>.
/// </summary>
public sealed class RealSubmissionOfAccountSpec : SingleResultSpecification<Submission>
{
    /// <param name="formId">The form.</param>
    /// <param name="accountId">The account's id, as the earlier response stored it.</param>
    public RealSubmissionOfAccountSpec(long formId, string accountId)
    {
        long? appUserId = long.TryParse(accountId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
        Query.Where(s => s.FormId == formId && !s.IsTestSubmission
                && ((s.SubmitterId == null && s.SubmittedBy == accountId && ExactText.Of(s.SubmittedBy) == accountId)
                    || (s.Submitter != null && s.Submitter.AuthProvider != Submitter.INTEGRATION_PROVIDER
                        && ((s.Submitter.AppUserId != null && s.Submitter.AppUserId == appUserId)
                            || (s.Submitter.AppUserId == null && s.Submitter.ExternalSubjectId == accountId
                                && ExactText.Of(s.Submitter.ExternalSubjectId) == accountId)))))
            .AsNoTracking();
    }
}
