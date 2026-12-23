using Ardalis.Specification;
using Endatix.Core.Entities;

namespace Endatix.Core.Specifications;

/// <summary>The form version a response is bound to, and what decides whether the response is still open.</summary>
public sealed record StartedVersion(
    long DefinitionId,
    DateTime Version,
    DateTime? TokenExpiresAt,
    bool IsComplete,
    CollectionStatus CollectionStatus)
{
    /// <summary>Completed, or closed in any outcome, one a host registers included.</summary>
    public bool HasEnded => IsComplete || CollectionStatus.Phase == CollectionPhase.Closed;
}

/// <summary>
/// The version of a live response on this live form and tenant, when that version is a live one of the same form. The
/// tenant is explicit because the caller may have none. A version still flagged as a draft counts: a new form's
/// first version goes live with that flag. A response is only ever bound to a version that was live, but staff can
/// edit a version by its id afterwards; the respondent then gets the edited one, as when reading the response.
/// </summary>
public sealed class StartedVersionSpec : SingleResultSpecification<Submission, StartedVersion>
{
    /// <summary>All three ids are required: a response of another form or tenant has no version here.</summary>
    public StartedVersionSpec(long submissionId, long formId, long tenantId) =>
        Query.IgnoreQueryFilters()
            .Where(submission => submission.Id == submissionId
                && submission.FormId == formId
                && submission.TenantId == tenantId
                && !submission.IsDeleted
                && !submission.Form.IsDeleted
                && submission.FormDefinition.FormId == formId
                && !submission.FormDefinition.IsDeleted)
            .AsNoTracking()
            .Select(submission => new StartedVersion(
                submission.FormDefinitionId,
                submission.FormDefinition.ModifiedAt ?? submission.FormDefinition.CreatedAt,
                submission.Token!.ExpiresAt,
                submission.IsComplete,
                submission.CollectionStatus));
}
