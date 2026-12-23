using Ardalis.Specification;
using Endatix.Core.Entities;

namespace Endatix.Core.Specifications;

/// <summary>The form version an earlier response is bound to, and what decides whether a new response may keep it.</summary>
public sealed record EarlierResponseVersion(
    long DefinitionId,
    bool IsComplete,
    CollectionStatus CollectionStatus,
    DateTime? ExpiresAt,
    DateTime? DeletedAt)
{
    /// <summary>
    /// How long after its access ended a response may be replaced on its own version. It covers a page left open over
    /// a weekend, and keeps an old token from opening a retired version for good.
    /// </summary>
    public static readonly TimeSpan ReplaceableFor = TimeSpan.FromDays(7);

    /// <summary>
    /// Whether a new response may stay on this version: the earlier one was not finished, and it expired or was
    /// deleted, whichever came first, at most <see cref="ReplaceableFor"/> ago. While it is still open its respondent
    /// saves it instead.
    /// </summary>
    public bool IsReplaceableAt(DateTime now) => !WasFinished && EndedAt <= now && now - EndedAt <= ReplaceableFor;

    /// <summary>Completed, or closed in any outcome. Unlike a token's after-completion rule, no setting lifts it.</summary>
    private bool WasFinished => IsComplete || CollectionStatus.Phase == CollectionPhase.Closed;

    private DateTime? EndedAt => ExpiresAt < DeletedAt ? ExpiresAt : DeletedAt ?? ExpiresAt;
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
                submission.CollectionStatus,
                submission.Token!.ExpiresAt,
                submission.DeletedAt));
}
