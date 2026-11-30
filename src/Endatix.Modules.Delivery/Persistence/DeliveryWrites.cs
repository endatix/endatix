using System.Globalization;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Modules.Delivery.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Endatix.Modules.Delivery.Persistence;

internal sealed class DeliveryWrites(DeliveryDbContext db, ITransactionLock locks, DeliveryJobTypes types)
{
    internal string JobType(string targetKind) => types.For(targetKind);

    internal bool CanBind(DeliveryRecord row, RunBinding binding) =>
        binding.JobType == JobType(row.TargetKind) && row.Bind(binding);
    internal Task<IDbContextTransaction> BeginAsync(string key, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var request = new TransactionLockRequest(TransactionLockScopes.DELIVERY, key) { Timeout = TimeSpan.FromSeconds(15) };
        return locks.BeginLockedTransactionAsync(db.Database, request, ct);
    }

    internal async Task<T> UpdateAsync<T>(DeliveryRun run, Func<DeliveryRecord?, Task<T>> update, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(run.TenantId);
        var key = string.Create(CultureInfo.InvariantCulture, $"row:{run.TenantId}:{run.DeliveryId}");
        await using var transaction = await BeginAsync(key, ct);
        var row = await db.Deliveries.SingleOrDefaultAsync(d =>
            d.TenantId == run.TenantId && d.Id == run.DeliveryId && d.Run == run.Run, ct);
        var result = await update(row);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    internal Task<MessageInput> ReadMessageAsync(DeliveryRecord row, CancellationToken ct) =>
        db.Messages.Where(m => m.TenantId == row.TenantId && m.Id == row.MessageId)
            .Select(m => new MessageInput(m.EventKey, m.EventType, m.ContentType, m.Content, m.OccurredAt)).SingleAsync(ct);

    internal Task<bool> BindAsync(RunBinding binding, CancellationToken ct) =>
        UpdateAsync(binding.Delivery, row => Task.FromResult(row is not null && CanBind(row, binding)), ct);
}
