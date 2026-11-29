using System.Diagnostics.CodeAnalysis;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Endatix.Infrastructure.Features.FormPublications;

/// <summary>The delivery could not establish a durable publication outcome and can be retried.</summary>
[Experimental("ENDATIX0009")]
public sealed class PublicationRetryException : Exception
{
    private PublicationRetryException(string message, Exception? cause = null) : base(message, cause) { }

    internal static PublicationRetryException FailureUnresolved(Exception? cause = null) =>
        new("The publication failure could not be confirmed.", cause);

    internal static PublicationRetryException StagePending() =>
        new("The publication stage claim could not be settled.");
}

internal sealed class PublicationFailures(AppDbContext db, PublicationLock formLock)
{
    internal Task EnsureAsync(PublicationKey key, Predicate<string> expected, CancellationToken ct) =>
        EnsureAsync(key, new FailureCondition(expected, PublicationProgress.STAGE_FAILURE), ct);

    internal async Task EnsureAsync(PublicationKey key, FailureCondition failure, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await ReconcileAsync(key, failure, deadline.Token);
        }
        catch (PublicationRetryException)
        {
            throw;
        }
        catch (Exception error)
        {
            ct.ThrowIfCancellationRequested();
            throw PublicationRetryException.FailureUnresolved(error);
        }
    }

    private async Task ReconcileAsync(PublicationKey key, FailureCondition failure, CancellationToken ct)
    {
        // Intent and terminal status commit separately. After a lost acknowledgement only this
        // conditional writer may run again, even on the next host or job attempt.
        const int maxAttempts = 4;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var (state, unconfirmed) = await formLock.ExecuteAsync<PublicationFailures, FailureObservation>(
                (key.TenantId, key.FormId), (writer, token) => writer.MarkAsync(key, failure, token), ct);
            if (!unconfirmed && state is FailureObservation.Confirmed or FailureObservation.Advanced)
            {
                return;
            }
        }
        throw PublicationRetryException.FailureUnresolved();
    }

    private async Task<(FailureObservation, bool)> MarkAsync(PublicationKey key, FailureCondition failure, CancellationToken ct)
    {
        var receipt = await PublicationLock.VisibleRows(db, key).SingleOrDefaultAsync(ct);
        if (receipt is null)
        {
            return (FailureObservation.Missing, false);
        }
        if (receipt.CompletedAt is not null || !failure.Expected(receipt.Status))
        {
            return (receipt.Status == "failed" && receipt.CompletedAt is not null
                ? FailureObservation.Confirmed : FailureObservation.Advanced, false);
        }
        if (failure.ClaimUntil is { } until && PublicationProgress.ClaimUntil(db, receipt) != until)
        {
            return (FailureObservation.Advanced, false);
        }
        return await WriteAsync(receipt, failure.Reason, ct);
    }

    private async Task<(FailureObservation, bool)> WriteAsync(FormPublication receipt, string reason, CancellationToken ct)
    {
        if (PublicationProgress.FailureIntent(db, receipt) is not { } intent)
        {
            PublicationProgress.RequestFailure(db, receipt, reason);
            await db.SaveChangesAsync(ct);
            return (FailureObservation.Intent, true);
        }
        if (intent == PublicationProgress.NUMBER_FAILURE)
        {
            receipt.FailNumberReconciliation();
        }
        else
        {
            receipt.Fail();
        }
        PublicationProgress.ClearClaim(db, receipt);
        await db.SaveChangesAsync(ct);
        return (FailureObservation.Confirmed, true);
    }

    private enum FailureObservation { Missing, Advanced, Intent, Confirmed }
}

internal sealed record FailureCondition(Predicate<string> Expected, string Reason, DateTime? ClaimUntil = null);
