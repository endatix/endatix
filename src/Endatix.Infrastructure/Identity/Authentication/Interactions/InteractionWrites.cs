using Endatix.Infrastructure.Data.Locking;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenIddict.Server;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace Endatix.Infrastructure.Identity.Authentication.Interactions;

// One scoped write transaction spans OpenIddict's protocol handlers and the application
// row. Success is committed by the response handler, before anything leaves the API.
internal sealed class InteractionWrites(AppIdentityDbContext db, InteractionStore store, ITransactionLock admission)
{
    internal const int CAPACITY = 4096;
    private static readonly TransactionLockRequest _budget = new(TransactionLockScopes.OAUTH_INTERACTION_STARTS, "identity")
    {
        Timeout = TimeSpan.FromSeconds(5)
    };
    private IDbContextTransaction? _transaction;
    private bool _admitted;
    private DateTime? _deadline;

    internal Task RunAsync(ProcessRequestContext context, Func<ValueTask> handle) =>
        new SingleConsentAttempt(db).ExecuteAsync(async () =>
        {
            var ct = context.CancellationToken;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            _transaction = tx;
            if (context.Transaction.GetProperty<OAuthInteraction>(BrowserInteraction.DISPLAY) is null && !await ReserveAsync(ct))
            {
                context.Reject(Errors.TemporarilyUnavailable);
                return;
            }
            await handle();
        });

    private async Task<bool> ReserveAsync(CancellationToken ct)
    {
        try
        {
            await admission.AcquireAsync(db.Database, _budget, ct);
        }
        catch (TransactionLockTimeoutException) { return false; }
        var rows = db.Set<OAuthInteraction>();
        await rows.Where(i => i.ExpiresAt <= store.Now).OrderBy(i => i.ExpiresAt).Take(64).ExecuteDeleteAsync(ct);
        _admitted = await rows.Take(CAPACITY).CountAsync(ct) < CAPACITY;
        // Keep bounded cleanup progress even if a database inherited more than the cap.
        if (!_admitted)
        {
            await _transaction!.CommitAsync(ct);
        }

        return _admitted;
    }

    internal async Task<bool> InsertAsync(OAuthInteraction row, CancellationToken ct)
    {
        if (!_admitted || db.Database.CurrentTransaction != _transaction)
        {
            throw new InvalidOperationException("Interaction capacity was not reserved.");
        }

        _deadline = row.ExpiresAt;
        return await store.AddAsync(row, ct);
    }

    internal async Task<bool> ConsumeResumeAsync(OAuthInteraction row, HttpRequest request, CancellationToken ct)
    {
        if (!InteractionStore.MatchesCookie(row, request) || !await store.AvailableAsync(row, ct))
        {
            return false;
        }

        var consumed = await store.Live.Where(i => i.Id == row.Id && i.ResumeHash == row.ResumeHash && i.CookieHash == row.CookieHash
            && i.Decision == row.Decision && i.AssertionId == row.AssertionId
            && i.ApprovedScopeText == row.ApprovedScopeText && i.RequestedScopeText == row.RequestedScopeText)
            .ExecuteUpdateAsync(update => update.SetProperty(i => i.Completed, true), ct);
        if (consumed != 1)
        {
            return false;
        }

        _deadline = await store.HoldApproverAsync(row, ct);
        return _deadline.HasValue;
    }

    internal async Task<bool> CommitAsync(CancellationToken ct)
    {
        if (_deadline.HasValue && store.Now >= _deadline.Value)
        {
            return false;
        }

        await _transaction!.CommitAsync(ct);
        return true;
    }
}
