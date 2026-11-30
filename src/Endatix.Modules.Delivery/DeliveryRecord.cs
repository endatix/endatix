using Endatix.Modules.Delivery.Contracts;

namespace Endatix.Modules.Delivery;

internal sealed class DeliveryRecord
{
    public long Id { get; set; }
    public long TenantId { get; init; }
    public required string ProducerKind { get; init; }
    public long ProducerId { get; init; }
    public required string TargetKind { get; init; }
    public long TargetId { get; init; }
    public required string TriggerKey { get; init; }
    public long MessageId { get; init; }
    public string Shape { get; init; } = "single";
    public string? BatchKey { get; init; }
    public string Status { get; private set; } = "pending";
    public int Run { get; private set; } = 1;
    public long? CurrentRunResendUserId { get; private set; }
    public long? CurrentJobId { get; private set; }
    public DateTimeOffset? NextAttemptAt { get; private set; }
    public string? LastErrorCode { get; private set; }
    public int? LastHttpStatus { get; private set; }
    public int? FoldedCount { get; init; }
    public DateTimeOffset? FirstEventAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; private set; }

    internal DeliveryRun Identity => new(TenantId, Id, Run);
    internal DeliveryDestination Destination => new(new(TenantId, ProducerKind, ProducerId), TargetKind, TargetId, TriggerKey);

    internal bool Bind(RunBinding binding)
    {
        if (binding.JobId <= 0 || Identity != binding.Delivery || Status is not ("pending" or "retrying" or "sending")
            || (CurrentJobId.HasValue && CurrentJobId != binding.JobId))
        {
            return false;
        }

        CurrentJobId = binding.JobId;
        return true;
    }

    internal bool Ready(RunBinding binding) => Status is "pending" or "retrying" && CurrentJobId == binding.JobId;

    internal void Advance(long? resendUserId)
    {
        Run++;
        CurrentRunResendUserId = resendUserId;
        CurrentJobId = null;
        Change("pending", null);
    }

    internal void Change(string status, string? error, DateTimeOffset? completed = null)
    {
        Status = status;
        LastErrorCode = error;
        CompletedAt = completed;
        NextAttemptAt = null;
        LastHttpStatus = null;
    }

    internal void Schedule(DateTimeOffset? next) => NextAttemptAt = next?.ToUniversalTime();
    internal void RecordHttpStatus(int? status) => LastHttpStatus = status;

    internal void Exhaust(DateTimeOffset now)
    {
        Status = "dead_lettered";
        LastErrorCode = "job_exhausted";
        NextAttemptAt = null;
        CompletedAt = now;
    }
}
