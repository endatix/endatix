using Ardalis.Specification;
using Endatix.Core.Entities;

namespace Endatix.Core.Specifications;

/// <summary>The form version an earlier response is bound to, and whether that response was finished.</summary>
public sealed record EarlierResponseVersion(long DefinitionId, bool IsComplete, CollectionStatus CollectionStatus)
{
    /// <summary>Completed, or closed in any outcome. Unlike a token's after-completion rule, no setting lifts it.</summary>
    public bool WasFinished => IsComplete || CollectionStatus.Phase == CollectionPhase.Closed;
}

/// <summary>
/// The version of the response this token was issued for, also when the response has expired or was deleted: a
/// respondent saves again exactly then. Same form and tenant only, and the version must still exist. It reads no
/// answers. Deleted rows count, so the query filters are off and the tenant is a condition of its own. The draft
/// flag does not count, because a form's first version goes live with it.
/// </summary>
public sealed class EarlierResponseVersionSpec : SingleResultSpecification<Submission, EarlierResponseVersion>
{
    /// <summary>All three are required: a token of another form or tenant finds nothing.</summary>
    public EarlierResponseVersionSpec(string token, long formId, long tenantId) =>
        Query.IgnoreQueryFilters()
            .Where(submission => submission.Token != null
                && submission.Token.Value == token
                && submission.FormId == formId
                && submission.TenantId == tenantId
                && submission.FormDefinition.FormId == formId
                && !submission.FormDefinition.IsDeleted)
            .AsNoTracking()
            .Select(submission => new EarlierResponseVersion(
                submission.FormDefinitionId,
                submission.IsComplete,
                submission.CollectionStatus));
}
