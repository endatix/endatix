using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;

namespace Endatix.Infrastructure.Data.Repositories;

internal static class DraftReceiptAttempts
{
    internal static async Task<Result<DraftResponse>> ExecuteAsync(
        Func<Task<Result<DraftResponse>?>> attemptWrite,
        Func<Result<DraftResponse>, Task<Result<DraftResponse>?>> reconcile)
    {
        var result = await RetryContentionAsync(attemptWrite);
        // A conceded write may have lost to the very receipt this request needs, even on the last attempt.
        return result is { Status: ResultStatus.Conflict, Existing: null }
            ? await RetryContentionAsync(() => reconcile(result))
            : result;
    }

    internal static async Task<Result<DraftResponse>> RetryContentionAsync(Func<Task<Result<DraftResponse>?>> transaction)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = await transaction();
            if (result is not null)
            {
                return result;
            }
        }
        return Result.Unavailable("The draft is busy. Retry with the same operation key.");
    }
}
