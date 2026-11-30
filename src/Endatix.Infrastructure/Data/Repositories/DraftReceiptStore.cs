using System.Data;
using Endatix.Core.Abstractions.Data;
using Endatix.Core.Abstractions.Repositories;
using Endatix.Core.Infrastructure.Result;
using Endatix.Core.UseCases.FormDrafts;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Endatix.Infrastructure.Data.Repositories;

internal sealed class DraftReceiptStore(AppDbContext db, IFormDraftRepository drafts, IUniqueConstraintViolationChecker unique)
    : IDraftReceiptStore
{
    public Task<Result<DraftResponse>> RecoverAsync(ScopedDraftRequest request, CancellationToken ct) =>
        DraftReceiptAttempts.RetryContentionAsync(() => LookupAsync(request, Result.NotFound("Form not found."), ct));

    public Task<Result<DraftResponse>> SaveAsync(ScopedDraftRequest request,
        Func<CancellationToken, Task<Result<DraftResponse>>> write, CancellationToken ct) =>
        DraftReceiptAttempts.ExecuteAsync(
            () => TransactionAsync(() => ReadOrRunAsync(request, () => SaveNewAsync(request, write, ct), ct), ct),
            stale => LookupAsync(request, stale, ct));

    private Task<Result<DraftResponse>?> LookupAsync(ScopedDraftRequest request, Result<DraftResponse> missing, CancellationToken ct) =>
        TransactionAsync(() => ReadOrRunAsync(request, () => Task.FromResult(missing), ct), ct);

    private Task<Result<DraftResponse>?> TransactionAsync(Func<Task<Result<DraftResponse>>> work, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(token => TryOnceAsync(work, token), ct);

    private async Task<Result<DraftResponse>?> TryOnceAsync(Func<Task<Result<DraftResponse>>> work, CancellationToken ct)
    {
        try
        {
            return await InTransactionAsync(work, ct);
        }
        catch (Exception error) when (IsContended(error))
        {
            return null;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    private async Task<Result<DraftResponse>> InTransactionAsync(Func<Task<Result<DraftResponse>>> work, CancellationToken ct)
    {
        // An unchanged replacement still needs a consistent view of a potentially unmaterialized head.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var result = await work();
        if (result.IsSuccess)
        {
            await transaction.CommitAsync(ct);
        }
        return result;
    }

    private async Task<Result<DraftResponse>> ReadOrRunAsync(ScopedDraftRequest request,
        Func<Task<Result<DraftResponse>>> whenMissing, CancellationToken ct)
    {
        var (owner, input) = request;
        var access = await drafts.ReadPublishedSourceAsync(owner.TenantId, owner.FormId, ct);
        if (!access.IsSuccess)
        {
            return access.ToErrorResult<DraftResponse>();
        }

        if (await FindAsync(owner, input.Key, ct) is { } previous)
        {
            return previous.Replay(input);
        }

        return await whenMissing();
    }

    private async Task<Result<DraftResponse>> SaveNewAsync(ScopedDraftRequest request,
        Func<CancellationToken, Task<Result<DraftResponse>>> write, CancellationToken ct)
    {
        var result = await write(ct);
        if (!result.IsSuccess)
        {
            return result;
        }

        var receipt = TrackReceipt(request, result.Value);
        _ = await db.SaveChangesAsync(ct);
        return receipt.Response;
    }

    internal DraftReceipt TrackReceipt(ScopedDraftRequest request, DraftResponse draft)
    {
        var response = draft with { Outcome = draft.Version == request.Input.Version ? "unchanged" : "saved" };
        var receipt = DraftReceipt.Record(request.Owner, request.Input, response);
        _ = db.DraftReceipts.Add(receipt);
        return receipt;
    }

    private Task<DraftReceipt?> FindAsync(DraftReceiptOwner owner, Guid key, CancellationToken ct) =>
        db.DraftReceipts.AsNoTracking().SingleOrDefaultAsync(row => row.FormId == owner.FormId &&
            row.TenantId == owner.TenantId && row.UserId == owner.UserId && row.Key == key, ct);

    private bool IsContended(Exception error) => error.GetBaseException() switch
    {
        PostgresException { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected } => true,
        SqlException { Number: 1205 } => true,
        _ => error is DbUpdateException update && unique.AnalyzeUniqueConstraint(update).IsUniqueConstraintViolation
    };
}
