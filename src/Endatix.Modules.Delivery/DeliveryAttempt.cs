namespace Endatix.Modules.Delivery;

internal sealed class DeliveryAttempt
{
    public long Id { get; set; }
    public long TenantId { get; init; }
    public long DeliveryId { get; init; }
    public int Run { get; init; }
    public int AttemptNo { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public int? DurationMs { get; private set; }
    public string? Outcome { get; private set; }
    public int? HttpStatus { get; set; }
    public string? RequestHeadersJson { get; init; }
    public string? ResponseHeadersJson { get; set; }
    public string? ResponseBody { get; set; }
    public string? ErrorCode { get; set; }
    public Guid? RequestId { get; init; }
    public bool IsManualResend { get; init; }
    public long? TriggeredByUserId { get; init; }

    internal void Close(string outcome, DateTimeOffset now)
    {
        Outcome = outcome;
        DurationMs = (int)Math.Clamp((now - StartedAt).TotalMilliseconds, 0, int.MaxValue);
    }
}

internal sealed class DeliveryQuota
{
    public long TenantId { get; init; }
    public required string QuotaKey { get; init; }
    public DateTimeOffset WindowStart { get; init; }
    public int Used { get; set; }
}
