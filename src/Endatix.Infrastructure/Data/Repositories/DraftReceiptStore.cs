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
        ExecuteAsync(() => ReadOrSaveAsync(request, null, ct), ct);

    public Task<Result<DraftResponse>> SaveAsync(ScopedDraftRequest request,
        Func<CancellationToken, Task<Result<DraftResponse>>> write, CancellationToken ct) =>
        ExecuteAsync(() => ReadOrSaveAsync(request, write, ct), ct);

    private async Task<Result<DraftResponse>> ExecuteAsync(Func<Task<Result<DraftResponse>>> work, CancellationToken ct)
    {
        // A serializable read also protects an unchanged or not-yet-materialized head.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = await db.Database.CreateExecutionStrategy().ExecuteAsync(token => TryOnceAsync(work, token), ct);
            // The draft writer can concede a unique-key race before this transaction can see its winner.
            if (attempt == 0 && result is { Status: ResultStatus.Conflict, Existing: null }) continue;
            if (result is not null) return result;
        }
        return Result.Unavailable("The draft is busy. Retry with the same operation key.");
    }

    private async Task<Result<DraftResponse>?> TryOnceAsync(Func<Task<Result<DraftResponse>>> work, CancellationToken ct)
    {
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var result = await work();
            if (result.IsSuccess) await transaction.CommitAsync(ct);
            return result;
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

    private async Task<Result<DraftResponse>> ReadOrSaveAsync(ScopedDraftRequest request,
        Func<CancellationToken, Task<Result<DraftResponse>>>? write, CancellationToken ct)
    {
        var (owner, input) = request;
        var access = await drafts.FindReadableFormAsync(owner.TenantId, owner.FormId, ct);
        if (!access.IsSuccess) return access.ToErrorResult<DraftResponse>();
        if (await FindAsync(owner, input.Key, ct) is { } previous) return previous.Replay(input);
        if (write is null) return Result.NotFound("Form not found.");
        var result = await write(ct);
        if (!result.IsSuccess) return result;
        var response = result.Value with { Outcome = result.Value.Version == input.Version ? "unchanged" : "saved" };
        db.DraftReceipts.Add(DraftReceipt.Record(owner, input, response));
        await db.SaveChangesAsync(ct);
        return response;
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
