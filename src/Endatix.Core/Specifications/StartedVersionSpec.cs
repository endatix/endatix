using Ardalis.Specification;
using Endatix.Core.Entities;

namespace Endatix.Core.Specifications;

/// <summary>The form version a response is bound to, and what decides whether the response is still open.</summary>
public sealed record StartedVersion(long DefinitionId, DateTime Version, DateTime? TokenExpiresAt);

/// <summary>
/// The version of a live response on this live form and tenant, when that version is a live one of the same form. The
/// tenant is explicit because the caller may have none. A version still flagged as a draft counts: a new form's
/// first version goes live with that flag, and a response is only ever bound to a version that was live.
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
                submission.Token!.ExpiresAt));
}
