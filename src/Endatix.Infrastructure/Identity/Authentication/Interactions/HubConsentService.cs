using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.Identity.OAuth;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

internal sealed class HubConsentService(InteractionStore store, NativeConsentAuthority native, HubDecisionWriter decisions) : IOAuthInteractions
{
    public async Task<Result<string>> LookupAsync(string userCode, CancellationToken ct)
    {
        if (await native.CurrentAsync(store, ct) is not { } current)
        {
            return Result.Forbidden();
        }

        if (!store.AdmitLookup(current.Session.UserId))
        {
            return Result.Unavailable("Too many device lookups. Try again later.");
        }

        if (userCode is not { Length: 8 } || !userCode.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)))
        {
            return Result.NotFound();
        }

        var row = await store.Live.AsNoTracking().SingleOrDefaultAsync(i => i.UserCode == userCode && i.Decision == null, ct);
        return row is null ? Result.NotFound() : row.Handle;
    }

    public async Task<Result<ConsentDisplay>> InspectAsync(string handle, CancellationToken ct)
    {
        if (await native.CurrentAsync(store, ct) is null)
        {
            return Result.Forbidden();
        }

        var row = await store.PendingAsync(handle, ct);
        return row is null ? Result.NotFound() : InteractionStore.Display(row);
    }

    public async Task<Result<ConsentReceipt>> DecideAsync(string handle, ConsentChoice choice, CancellationToken ct)
    {
        // Do not retry an ambiguous decision/commit. A lost receipt cannot produce another continuation.
        return await store.DecideOnceAsync(async () =>
        {
            var current = await native.CurrentAsync(store, ct);
            if (current is null)
            {
                return Result<ConsentReceipt>.Forbidden();
            }

            var row = await store.PendingAsync(handle, ct);
            if (row is null)
            {
                return Result<ConsentReceipt>.NotFound();
            }

            return await decisions.RecordAsync(row, (current, choice), ct);
        }, ct);
    }

}
