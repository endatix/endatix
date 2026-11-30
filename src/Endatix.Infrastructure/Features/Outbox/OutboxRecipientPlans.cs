using System.Text.Json;
using Endatix.Core.Abstractions.BackgroundJobs;
using Endatix.Core.Entities;
using Endatix.Infrastructure.Data;
using Endatix.Infrastructure.Data.Locking;
using Endatix.Outbox.Engine;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Endatix.Infrastructure.Features.Outbox;

internal sealed class OutboxRecipientPlan
{
    public long MessageId { get; init; }
    public long TenantId { get; init; }
    public required string Subscription { get; init; }
    public long? JobTenantId { get; init; }
    public required string RecipientKeys { get; init; }
    public int EnqueuedCount { get; init; }

    internal static void Configure(ModelBuilder model, string? ordinalCollation)
    {
        var plan = model.Entity<OutboxRecipientPlan>();
        plan.ToTable("OutboxRecipientPlans");
        plan.HasKey(row => new { row.MessageId, row.TenantId, row.Subscription });
        plan.Property(row => row.Subscription).HasMaxLength(128).UseCollation(ordinalCollation);
        plan.HasOne<OutboxMessage>().WithMany().HasForeignKey(row => row.MessageId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class OutboxRecipientPlans(AppDbContext database, ITransactionLock transactionLock, IServiceProvider services)
{
    private const int ENQUEUE_BATCH_SIZE = 128;

    internal async Task<IEnumerable<RecipientBatch>> BatchesAsync(IOutboxMessage message, OutboxJobSubscription subscription, CancellationToken token)
    {
        var plan = await GetOrCreateAsync(message, subscription, token);
        var scope = plan.JobTenantId is { } tenant ? JobScope.ForTenant(tenant) : JobScope.System;
        var delivery = new OutboxDelivery(message, scope);
        var keys = JsonSerializer.Deserialize<string[]>(plan.RecipientKeys)!;
        return keys.Skip(plan.EnqueuedCount).Select(key => subscription.Restore!(services, delivery, key))
            .Chunk(ENQUEUE_BATCH_SIZE).Select((jobs, index) =>
                new RecipientBatch(plan, plan.EnqueuedCount + (index * ENQUEUE_BATCH_SIZE) + jobs.Length, jobs));
    }

    internal Task RecordEnqueuedAsync(RecipientBatch batch, CancellationToken token) =>
        Rows(batch.Plan.MessageId, batch.Plan.TenantId, batch.Plan.Subscription)
            .Where(row => row.EnqueuedCount < batch.End)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.EnqueuedCount, batch.End), token);

    private IQueryable<OutboxRecipientPlan> Rows(long messageId, long tenantId, string subscription) =>
        database.Set<OutboxRecipientPlan>().AsNoTracking().Where(row =>
            row.MessageId == messageId && row.TenantId == tenantId && row.Subscription == subscription);

    private async Task<OutboxRecipientPlan> GetOrCreateAsync(IOutboxMessage message, OutboxJobSubscription subscription, CancellationToken token)
    {
        var rows = Rows(message.Id, message.TenantId, subscription.JobType);
        if (await rows.SingleOrDefaultAsync(token) is { } existing)
        {
            return existing;
        }

        var candidate = await ExpandAsync(message, subscription, token);
        var request = new TransactionLockRequest(TransactionLockScopes.OUTBOX_PLANNING, $"{message.Id}:{subscription.JobType}")
        {
            Timeout = TimeSpan.FromSeconds(3)
        };
        await using var transaction = await transactionLock.BeginLockedTransactionAsync(database.Database, request, token);
        var winner = await rows.SingleOrDefaultAsync(token) ?? await InsertAsync(candidate, token);
        await transaction.CommitAsync(token);
        return winner;
    }

    private async Task<OutboxRecipientPlan> ExpandAsync(IOutboxMessage message, OutboxJobSubscription subscription, CancellationToken token)
    {
        var requests = await subscription.PlanAsync(services, message, token);
        var prefix = OutboxSubscriptionServiceCollectionExtensions.DedupKeyFor(message, "");
        var keys = services.GetRequiredService<OutboxRecipientKeys>().Select(requests, prefix);
        return new OutboxRecipientPlan
        {
            MessageId = message.Id,
            TenantId = message.TenantId,
            Subscription = subscription.JobType,
            JobTenantId = requests.Count == 0 ? null : requests[0].Scope.TenantId,
            RecipientKeys = JsonSerializer.Serialize(keys)
        };
    }

    private async Task<OutboxRecipientPlan> InsertAsync(OutboxRecipientPlan candidate, CancellationToken token)
    {
        database.Add(candidate);
        await database.SaveChangesAsync(token);
        return candidate;
    }
}

internal sealed record RecipientBatch(OutboxRecipientPlan Plan, int End, BackgroundJobRequest[] Jobs);
