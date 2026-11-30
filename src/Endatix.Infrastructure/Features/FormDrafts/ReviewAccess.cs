using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Endatix.Infrastructure.Identity.Authentication;
using Endatix.Infrastructure.Multitenancy;

namespace Endatix.Infrastructure.Features.FormDrafts;

internal sealed class ReviewAccess(TenantReviewTransaction transactions, ReviewAuthority authority, TenantDraftReviewPolicy policy)
{
    internal Task<Result<T>> RunAsync<T>(ReviewCaller caller, Func<ReviewAuthorityCheck, Task<Result<T>>> work, CancellationToken ct) =>
        AuthorizeAsync((caller, false), work, ct);

    internal Task<Result<T>> AuthorizeAsync<T>((ReviewCaller Caller, bool RequiresHub) entry, Func<ReviewAuthorityCheck, Task<Result<T>>> work, CancellationToken ct) =>
        transactions.RunAsync(() => authority.InTransactionAsync<T>(entry.Caller, async check =>
        {
            var current = await check.CheckAsync((null, entry.RequiresHub), ct);
            if (!current.IsSuccess)
            {
                return current.ToErrorResult<T>();
            }
            var mode = await policy.CheckAsync(entry.Caller.Owner.TenantId, ct);
            return mode.IsSuccess ? await work(check) : mode.ToErrorResult<T>();
        }, ct), ct);
}
